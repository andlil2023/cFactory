using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed class RequestPolicyDispatchTests
{
    [Theory]
    [InlineData(false, ExecutionState.Failed)]
    [InlineData(true, ExecutionState.Stopped)]
    public async Task Preparation_failure_or_cancellation_finishes_the_existing_row_without_a_local_call(
        bool cancel, ExecutionState expected)
    {
        var store = new InMemoryRunStore();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(true, null, 0, 0));
        var context = await ContextAsync(store);
        using var cts = new CancellationTokenSource();
        var step = new JudgedStep(() =>
        {
            if (cancel)
            {
                cts.Cancel();
                cts.Token.ThrowIfCancellationRequested();
            }
            throw new InvalidOperationException("synthetic preparation failure");
        });
        var execution = NewRunner(store, runner).RunJudgedStepAsync(step, context, cts.Token);
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution);
        else
            Assert.Contains("synthetic preparation failure", (await execution)!.Reason);

        var row = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
        Assert.Equal(expected, row.State);
        Assert.Empty(runner.Calls);
        var receipt = Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id));
        Assert.Equal(row.Id, receipt.ExecutionId);
        Assert.False(receipt.Prepared);
        Assert.Null(receipt.IncludedRules);
        Assert.Equal(RequestDispatchEvidence.NotDispatched, receipt.Dispatch);
    }

    [Fact]
    public async Task Stop_during_intent_write_preserves_prepared_empty_selection_without_calling_the_runner()
    {
        using var cts = new CancellationTokenSource();
        var store = new InMemoryRunStore
        {
            BeforeSavingRequestPolicy = receipt =>
            {
                if (receipt.Dispatch == RequestDispatchEvidence.IntentRecorded) cts.Cancel();
                return Task.CompletedTask;
            },
        };
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(true, null, 0, 0));
        var context = await ContextAsync(store);
        var step = new JudgedStep(() => new PreparedPrompt("instructions", new PromptPolicy([])));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewRunner(store, runner).RunJudgedStepAsync(step, context, cts.Token));

        Assert.Empty(runner.Calls);
        var row = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
        Assert.Equal(ExecutionState.Stopped, row.State);
        var receipt = Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id));
        Assert.Equal(row.Id, receipt.ExecutionId);
        Assert.True(receipt.Prepared);
        Assert.Empty(receipt.IncludedRules!);
        Assert.Equal(RequestDispatchEvidence.NotDispatched, receipt.Dispatch);
    }

    [Theory]
    [InlineData(ExecutionState.Succeeded, false)]
    [InlineData(ExecutionState.Failed, false)]
    [InlineData(ExecutionState.Limited, false)]
    [InlineData(ExecutionState.Failed, true)]
    public async Task Intent_precedes_the_local_call_and_only_a_return_confirms_it(ExecutionState expected, bool throws)
    {
        var store = new InMemoryRunStore();
        var context = await ContextAsync(store);
        var snapshot = RuleSnapshot.Capture(new RuleSet([
            new Rule("policy", RuleKind.Coding, RuleSeverity.Must, [], [], "synthetic body"),
        ], []));
        await store.CaptureRuleSnapshotAsync(context.Run.Id, snapshot);
        var loaded = await new LoadRulesStep(new RulesLocation("unused", Explicit: true), store, store, new RepoConfig())
            .ExecuteAsync(context, (_, _) => Task.CompletedTask, default);
        Assert.True(loaded.Success);
        var rules = context.Rules.Rules;
        var prompt = "instructions\n" + RulePrompt.Block(rules);
        RequestPolicyReceipt? atEntry = null;
        var runner = new FakeAgentRunner
        {
            Handler = async (call, _, _) =>
            {
                atEntry = (await store.ListRequestPoliciesAsync(context.Run.Id)).SingleOrDefault();
                await call.OnOutput(new AgentOutput("text", "streamed"));
                if (throws) throw new InvalidOperationException("runner threw");
                return new AgentResult(expected == ExecutionState.Succeeded, "provider result", 7, 3,
                    UsageLimited: expected == ExecutionState.Limited);
            },
        };
        var step = new JudgedStep(() => new PreparedPrompt(prompt, new PromptPolicy(rules))) { Model = "fixture-model" };
        var execution = NewRunner(store, runner).RunJudgedStepAsync(step, context, default);
        if (expected == ExecutionState.Limited)
            await Assert.ThrowsAsync<UsageLimitException>(() => execution);
        else if (expected == ExecutionState.Succeeded)
            Assert.Null(await execution);
        else
            Assert.Contains(throws ? "runner threw" : "provider result", (await execution)!.Reason);

        var request = Assert.Single(runner.Calls).Request;
        Assert.Equal(("review", "fixture-model", prompt, context.WorkingDirectory, ToolProfile.WorktreeRead),
            (request.Role, request.Model, request.Prompt, request.WorkingDirectory, request.Tools));
        var row = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
        Assert.Equal(expected, row.State);
        Assert.Equal((throws ? 0 : 7, throws ? 0 : 3), (row.InputTokens, row.OutputTokens));
        Assert.Contains(await store.ListOutputAsync(row.Id), line => line.Kind == "text" && line.Text == "streamed");
        Assert.NotNull(atEntry);
        Assert.Equal(row.Id, atEntry.ExecutionId);
        Assert.True(atEntry.Prepared);
        Assert.Equal(snapshot.Revision, atEntry.PolicyRevision);
        Assert.Equal(new RequestRuleReference(0, snapshot.Inventory[0].Revision), Assert.Single(atEntry.IncludedRules!));
        Assert.Equal(RequestDispatchEvidence.IntentRecorded, atEntry.Dispatch);
        Assert.Equal(atEntry with { Dispatch = throws ? RequestDispatchEvidence.IntentRecorded : RequestDispatchEvidence.RunnerReturned },
            Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id)));
    }

    [Theory]
    [InlineData(RequestDispatchEvidence.IntentRecorded, RequestDispatchEvidence.RunnerReturned, false)]
    [InlineData(RequestDispatchEvidence.RunnerReturned, RequestDispatchEvidence.IntentRecorded, false)]
    [InlineData(RequestDispatchEvidence.IntentRecorded, RequestDispatchEvidence.RunnerReturned, true)]
    [InlineData(RequestDispatchEvidence.RunnerReturned, RequestDispatchEvidence.IntentRecorded, true)]
    public async Task Faulted_or_stalled_journal_write_neither_masks_provider_error_nor_gates_execution(
        RequestDispatchEvidence failingWrite, RequestDispatchEvidence durablePhase, bool stall)
    {
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempted = false;
        var store = new InMemoryRunStore
        {
            BeforeSavingRequestPolicy = receipt =>
            {
                if (receipt.Dispatch != failingWrite) return Task.CompletedTask;
                attempted = true;
                return stall ? releaseWrite.Task : Task.FromException(new IOException("journal is unavailable"));
            },
        };
        var context = await ContextAsync(store);
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(false, "original provider failure", 2, 1));
        var step = new JudgedStep(() => new PreparedPrompt("instructions"));

        StepEnd? end;
        try
        {
            // The stalled write cannot finish until after the whole execution has completed.
            end = await NewRunner(store, runner).RunJudgedStepAsync(step, context, default).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseWrite.TrySetCanceled();
        }

        Assert.True(attempted);
        Assert.Single(runner.Calls);
        Assert.Contains("original provider failure", end!.Reason);
        var row = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
        Assert.Equal(ExecutionState.Failed, row.State);
        Assert.Equal("original provider failure", row.Error);
        var receipt = Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id));
        Assert.Equal(row.Id, receipt.ExecutionId);
        Assert.True(receipt.Prepared);
        Assert.Null(receipt.IncludedRules);
        Assert.Equal(durablePhase, receipt.Dispatch);
    }

    [Fact]
    public async Task Contended_sqlite_intent_does_not_keep_the_runner_from_releasing_the_write_lock()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-policy-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, "runs.db");
        try
        {
            await using var store = new SqliteRunStore(database, TimeProvider.System);
            await store.InitializeAsync();
            var context = new RunContext(await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo"), "worktree");
            await using var competingWriter = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
            await competingWriter.OpenAsync();
            SqliteTransaction? heldWrite = null;
            var entryReceipts = -1;
            var runner = new FakeAgentRunner
            {
                Handler = async (_, _, _) =>
                {
                    entryReceipts = (await store.ListRequestPoliciesAsync(context.Run.Id)).Count;
                    heldWrite!.Rollback();
                    return new AgentResult(true, null, 2, 1);
                },
            };
            var step = new JudgedStep(() =>
            {
                // Preparation follows the last execution-output commit. Hold the lock until the runner enters.
                heldWrite = competingWriter.BeginTransaction(deferred: false);
                return new PreparedPrompt("instructions", new PromptPolicy([]));
            });
            var steps = new StepRunner(store, runner, new FakeWorkspaceProvider(), new FactoryConfig(), _ => Task.CompletedTask);
            try
            {
                var end = await Task.Run(() => steps.RunJudgedStepAsync(step, context, default)).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Null(end);
                Assert.Single(runner.Calls);
                Assert.Equal(0, entryReceipts);
                var row = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
                Assert.Equal(ExecutionState.Succeeded, row.State);
                var receipt = Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id));
                Assert.Equal(row.Id, receipt.ExecutionId);
                Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
                Assert.Empty(receipt.IncludedRules!);

                await store.SaveRequestPolicyAsync(receipt with { Dispatch = RequestDispatchEvidence.IntentRecorded });
                Assert.Equal(RequestDispatchEvidence.RunnerReturned,
                    Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id)).Dispatch);
            }
            finally { heldWrite?.Dispose(); }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Failure_obtaining_the_review_prompt_diff_does_not_create_a_child_execution()
    {
        var store = new InMemoryRunStore();
        var context = await ContextAsync(store);
        context.Workspace = new Workspace("repo", "worktree", "branch", "gitdir", "gitfile");
        var workspace = new FakeWorkspaceProvider();
        workspace.Throws["diff"] = new WorkspaceException("synthetic diff failure");
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(true, null, 3, 2));
        var step = new ImplementStep([new ReviewCheck(store, workspace, [])]);

        var end = await NewRunner(store, runner, workspace).RunAgentStepAsync(step, context, default);

        Assert.Contains("synthetic diff failure", end!.Reason);
        Assert.Equal("implement", Assert.Single(runner.Calls).Request.Role);
        var parent = Assert.Single(await store.ListExecutionsAsync(context.Run.Id));
        Assert.Equal("implement", parent.Stage);
        Assert.Equal(ExecutionState.Failed, parent.State);
        var receipt = Assert.Single(await store.ListRequestPoliciesAsync(context.Run.Id));
        Assert.Equal(parent.Id, receipt.ExecutionId);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
        Assert.Empty(receipt.IncludedRules!); // The implementation was prepared with no Markdown rules.
    }

    [Fact]
    public async Task Reopening_sqlite_preserves_both_task_review_receipts_at_the_same_attempt()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-policy-" + Guid.NewGuid().ToString("N"));
        var database = Path.Combine(root, "runs.db");
        try
        {
            long runId;
            var capture = RuleSnapshot.Capture(new RuleSet([
                new Rule("names", RuleKind.Review, RuleSeverity.Should, [], [], "Use descriptive names."),
            ], []));
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo");
                runId = run.Id;
                await store.AddTasksAsync(runId, 1, [new TaskDraft("Task", "Implement it.", [], [])]);
                await store.CaptureRuleSnapshotAsync(runId, capture);
                var context = new RunContext(run, root)
                {
                    Workspace = new Workspace("repo", root, "branch", "gitdir", "gitfile"), TaskNumber = 1,
                };
                Assert.True((await new LoadRulesStep(new RulesLocation("unused", Explicit: true), store, store, new RepoConfig())
                    .ExecuteAsync(context, (_, _) => Task.CompletedTask, default)).Success);
                var workspace = new FakeWorkspaceProvider();
                var runner = new FakeAgentRunner();
                runner.Script(new AgentResult(true, null, 0, 0), new AgentResult(true, null, 0, 0, "not a verdict"),
                    new AgentResult(true, null, 0, 0, """{"summary":"ok","findings":[]}"""));
                var steps = new StepRunner(store, runner, workspace, new FactoryConfig(), _ => Task.CompletedTask);
                Assert.Null(await steps.RunAsync(new ImplementStep([new ReviewCheck(store, workspace, [])]), context, default));
                Assert.Equal(new[] { "implement", "review", "review" }, runner.Requests.Select(r => r.Role));
            }

            await using var reopened = new SqliteRunStore(database, TimeProvider.System);
            await reopened.InitializeAsync();
            var rows = (await reopened.ListExecutionsAsync(runId)).Where(e => e.Stage == "review").ToArray();
            Assert.Equal(new[] { 1, 1 }, rows.Select(e => e.Attempt));
            var receipts = (await reopened.ListRequestPoliciesAsync(runId)).Where(r => rows.Any(e => e.Id == r.ExecutionId)).ToArray();
            Assert.Equal(rows.Select(e => e.Id), receipts.Select(r => r.ExecutionId));
            Assert.All(receipts, r =>
            {
                Assert.Equal(RequestDispatchEvidence.RunnerReturned, r.Dispatch);
                Assert.Equal(capture.Revision, r.PolicyRevision);
                Assert.Equal(new RequestRuleReference(0, capture.Inventory[0].Revision), Assert.Single(r.IncludedRules!));
            });
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task Prepared_nested_request_preserves_the_string_only_attempt_service_contract()
    {
        var services = new StringOnlyAttemptServices();
        var notes = new[] { "note" };
        using var cts = new CancellationTokenSource();
        var result = await services.RunPreparedAgentAsync("handoff-correction", "implement", ToolProfile.WorktreeRead,
            new PreparedPrompt("correct only the handoff", new PromptPolicy([])), notes, cts.Token);

        var call = Assert.Single(services.Calls);
        Assert.Equal(("handoff-correction", "implement", ToolProfile.WorktreeRead, "correct only the handoff", cts.Token),
            (call.Stage, call.Role, call.Tools, call.Text, call.Token));
        Assert.Equal(notes.AsEnumerable(), call.Notes);
        Assert.Same(services.Result, result);
    }

    private sealed class StringOnlyAttemptServices : IAttemptServices
    {
        public CheckAgentRun Result { get; } = new(7, "corrected handoff", []);
        public List<(string Stage, string Role, ToolProfile Tools, string Text, IReadOnlyList<string> Notes, CancellationToken Token)> Calls { get; } = [];

        public Task WriteAsync(string kind, string text) => Task.CompletedTask;

        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
            IReadOnlyList<string> notes, CancellationToken ct)
        {
            Calls.Add((stepName, role, tools, prompt, notes, ct));
            return Task.FromResult(Result);
        }
    }

    private static async Task<RunContext> ContextAsync(InMemoryRunStore store) =>
        new(await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo"), "worktree");

    private static StepRunner NewRunner(InMemoryRunStore store, FakeAgentRunner runner, FakeWorkspaceProvider? workspace = null) =>
        new(store, runner, workspace ?? new FakeWorkspaceProvider(), new FactoryConfig(), _ => Task.CompletedTask);

    private sealed class JudgedStep(Func<PreparedPrompt> prepare) : IJudgedAgentStep, IPreparesJudgedPrompt
    {
        public string Name => "fixture-review";
        public string Role => "review";
        public ToolProfile Tools => ToolProfile.WorktreeRead;
        public string? Model { get; init; }
        public string Unreadable => "unreadable";
        public PreparedPrompt PreparePrompt(RunContext context) => prepare();
        public string BuildPrompt(RunContext context) => PreparePrompt(context).Text;
        public Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
            Func<string, string, Task> write, CancellationToken ct) => Task.FromResult<StepResult?>(StepResult.Ok);
    }
}
