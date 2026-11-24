using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Rules loaded at the start of a repository run, and checks that run an agent as their own execution.</summary>
public partial class RunSchedulerTests
{
    private const string GeneralRule = "---\nkind: coding\n---\nKeep methods short.\n";
    private const string ElsewhereRule = "---\nkind: coding\nrepos: [elsewhere]\n---\nUse tabs.\n";

    /// <summary>A rules folder in a temp directory, deleted on dispose.</summary>
    private sealed class TempRules : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "cfactory-rules-" + Guid.NewGuid().ToString("N"));

        public string Folder => Path.Combine(_root, "rules");

        public TempRules(params (string Name, string Content)[] files)
        {
            Directory.CreateDirectory(Folder);
            foreach (var (name, content) in files) File.WriteAllText(Path.Combine(Folder, name), content);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
    }

    private static async Task<List<(string Kind, string Text)>> OutputOfStage(InMemoryRunStore store, long runId, string stage) =>
        await OutputOf(store, Assert.Single(await store.ListExecutionsAsync(runId), e => e.Stage == stage));

    [Fact]
    public async Task Load_rules_runs_first_and_lists_the_rules_that_apply()
    {
        using var rules = new TempRules(("general.md", GeneralRule), ("other.md", ElsewhereRule));
        await using var h = new Harness(rulesFolder: rules.Folder);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "commit"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Succeeded, executions[0].State);
        Assert.Equal("factory", executions[0].Role);
        Assert.Equal([("system", "load-rules"), ("system", "rule general (coding, must)")],
            await OutputOfStage(h.Store, run.Id, "load-rules"));
    }

    [Fact]
    public async Task A_malformed_rule_file_fails_the_run_before_any_worktree_exists()
    {
        using var rules = new TempRules(("general.md", GeneralRule), ("bad.md", "no front matter here\n"));
        await using var h = new Harness(rulesFolder: rules.Folder);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var bad = Path.Combine(rules.Folder, "bad.md");
        Assert.Equal($"Step 'load-rules' failed: 1 rule file(s) cannot be used: {bad}: no front matter",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("load-rules", execution.Stage);
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.DoesNotContain("create", h.Workspaces.Calls);
        Assert.Empty(h.Runner.Requests);
    }

    [Fact]
    public async Task A_missing_explicit_rules_folder_fails_the_run()
    {
        using var rules = new TempRules();
        await using var h = new Harness(rulesFolder: Path.Combine(rules.Folder, "missing"));
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var reason = (await h.Store.GetRunAsync(run.Id))!.FailureReason;
        Assert.StartsWith("Step 'load-rules' failed: 1 rule file(s) cannot be used: ", reason);
        Assert.EndsWith("rules folder not found", reason);
        Assert.Empty(h.Workspaces.Calls);
        Assert.Empty(h.Runner.Requests);
    }

    [Fact]
    public async Task No_rules_folder_means_no_rules()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(("system", "no rules apply to r"), (await OutputOfStage(h.Store, run.Id, "load-rules"))[1]);
        Assert.DoesNotContain("<rules>", Assert.Single(h.Runner.Requests).Prompt);
    }

    [Fact]
    public async Task The_implement_execution_notes_its_rules()
    {
        using var rules = new TempRules(("general.md", GeneralRule), ("other.md", ElsewhereRule));
        await using var h = new Harness(rulesFolder: rules.Folder);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(("system", "rules: general"), (await OutputOfStage(h.Store, run.Id, "implement"))[1]);
        var prompt = Assert.Single(h.Runner.Requests).Prompt;
        Assert.Contains("<rule id=\"general\" kind=\"coding\" severity=\"must\" paths=\"all\">", prompt);
        Assert.DoesNotContain("Use tabs.", prompt);
    }

    private static readonly string ProbeWorktree = Path.Combine(Path.GetTempPath(), "cfactory-probe-wt", "run-1");

    /// <summary>Points the run at a (fake) worktree without the store, as PrepareWorkspaceStep would.</summary>
    private sealed class EnterWorktreeStep : IFactoryStep
    {
        public string Name => "enter-worktree";

        public Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
        {
            context.Workspace = new Workspace(@"C:\repos\r", ProbeWorktree, "cfactory/run-1", @"C:\repos\r\.git\worktrees\run-1",
                "gitdir: fake");
            context.WorkingDirectory = ProbeWorktree;
            return Task.FromResult(StepResult.Ok);
        }
    }

    /// <summary>Runs a "probe" agent through the services and accepts the attempt.</summary>
    private sealed class ProbeCheck : IAttemptCheck
    {
        public CheckAgentRun? Result { get; private set; }

        public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services,
            CancellationToken ct)
        {
            Result = await services.RunAgentAsync("probe", "review", ToolProfile.WorktreeRead, "p", ["note 1"], ct);
            return null;
        }
    }

    [Fact]
    public async Task A_check_can_run_an_agent_as_its_own_execution()
    {
        var probe = new ProbeCheck();
        await using var h = new Harness(steps: [new EnterWorktreeStep(), new ImplementStep([probe])]);
        var probeResult = new AgentResult(true, null, 5, 3, "the verdict");
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            await call.OnOutput(new AgentOutput("text", "looks fine"));
            return probeResult;
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["enter-worktree", "implement", "probe"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Succeeded, executions[1].State);
        var execution = executions[2];
        Assert.Equal("review", execution.Role);
        Assert.Equal(h.Config.ModelFor("review"), execution.Model);
        Assert.Equal(1, execution.Attempt);
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        Assert.Equal(5, execution.InputTokens);
        Assert.Equal(3, execution.OutputTokens);
        Assert.Equal(
            [("system", "probe, attempt 1 of 3"), ("system", "note 1"), ("text", "looks fine")],
            await OutputOf(h.Store, execution));

        var request = h.Runner.Requests[1];
        Assert.Equal("review", request.Role);
        Assert.Equal(h.Config.ModelFor("review"), request.Model);
        Assert.Equal("p", request.Prompt);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal(ProbeWorktree, request.WorkingDirectory);

        Assert.NotNull(probe.Result);
        Assert.Equal(execution.Id, probe.Result.ExecutionId);
        Assert.Equal("the verdict", probe.Result.FinalText);
        Assert.Equal([new AgentOutput("text", "looks fine")], probe.Result.Output);
    }

    [Fact]
    public async Task An_agent_failure_inside_a_check_fails_the_run_without_retry()
    {
        await using var h = new Harness(steps: [new EnterWorktreeStep(), new ImplementStep([new ProbeCheck()])]);
        h.Runner.Script(Ok, new AgentResult(false, "usage limit", 2, 1));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'probe' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["enter-worktree", "implement", "probe"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Failed, executions[1].State);
        Assert.Equal("Step 'probe' failed: usage limit", executions[1].Error);
        Assert.Equal(ExecutionState.Failed, executions[2].State);
        Assert.Equal("usage limit", executions[2].Error);
        Assert.Equal((2, 1), (executions[2].InputTokens, executions[2].OutputTokens));
        Assert.Equal(2, h.Runner.Calls.Count);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_agent_failure_inside_a_check_finishes_both_executions_when_a_first_finish_write_fails()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(steps: [new EnterWorktreeStep(), new ImplementStep([new ProbeCheck()])],
            wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Handler = (_, index, _) =>
        {
            if (index == 0) return Task.FromResult(Ok);
            // From here on the first finish of the probe and of the implement execution it judges both fail.
            flaky.FailFirstFinishOfEachExecution = true;
            return Task.FromResult(new AgentResult(false, "usage limit", 2, 1));
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'probe' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["enter-worktree", "implement", "probe"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Failed, executions[1].State);
        Assert.Equal("Step 'probe' failed: usage limit", executions[1].Error);
        Assert.Equal(ExecutionState.Failed, executions[2].State);
        Assert.Equal("usage limit", executions[2].Error);
    }

    [Fact]
    public async Task Stop_while_a_check_runs_an_agent_stops_both_executions()
    {
        await using var h = new Harness(steps: [new EnterWorktreeStep(), new ImplementStep([new ProbeCheck()])]);
        h.Runner.Handler = async (_, index, ct) =>
        {
            if (index == 0) return Ok;
            await Task.Delay(Timeout.Infinite, ct);
            return Ok;
        };

        var run = await h.SubmitRepoRunAsync();
        var probeCall = await h.Runner.WaitForCallAsync(1);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.True(probeCall.SawCancellation);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["enter-worktree", "implement", "probe"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Stopped, executions[1].State);
        Assert.Equal(ExecutionState.Stopped, executions[2].State);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
    }
}
