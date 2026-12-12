using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    private static readonly AgentResult Ok = new(true, null, 11, 7);

    private sealed class TestStep(string name, string role) : IAgentStep
    {
        public string Name { get; } = name;
        public string Role { get; } = role;
        public ToolProfile Tools => ToolProfile.None;
        public IReadOnlyList<IAttemptCheck> Checks => [];
        public string BuildPrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts) =>
            $"{Name}: {context.Run.Snapshot.Text}";
        public IReadOnlyList<string> Notes(RunContext context) => [];
    }

    private sealed class FixedPipeline(IReadOnlyList<IStep> steps) : IPipelineSelector
    {
        public IReadOnlyList<IStep> For(Run run) => steps;
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly string _workRoot = Path.Combine(Path.GetTempPath(), "cfactory-tests-" + Guid.NewGuid().ToString("N"));
        private Task _loop;
        public CancellationToken LoopToken => _cts.Token;
        public void AttachLoop(Task loop) => _loop = loop;

        public InMemoryRunStore Store { get; } = new();
        public FakeAgentRunner Runner { get; } = new();
        public FakeWorkspaceProvider Workspaces { get; } = new();
        public FakeCommandRunner Commands { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public RunScheduler Scheduler { get; }
        public FactoryConfig Config { get; }
        public string WorkRoot => _workRoot;
        public string WorktreeRoot => Path.Combine(_workRoot, "worktrees");
        public string RepoPath => Path.Combine(_workRoot, "repo");

        public Harness(int maxActiveRuns = 1, IReadOnlyList<IStep>? steps = null, Action<InMemoryRunStore>? seed = null, bool startLoop = true,
            Func<IRunStore, IRunStore>? wrapStore = null, Action<string, Exception>? onError = null, TimeSpan? retryDelay = null,
            int maxAttempts = 3, IReadOnlyList<VerifyCommand>? verify = null, bool review = false, string? rulesFolder = null,
            bool investigate = true, int? maxReplans = 0, int? maxTasks = null, int? maxAcceptanceCriteria = null, string? reviewModel = null,
            TimeProvider? time = null, Action<string>? log = null, int? usageLimitWaitMinutes = null,
            List<ReviewerConfig>? reviewers = null, int? maxReviewRounds = null, IBenchGrader? grader = null,
            List<ExternalDependency>? dependencies = null, bool selfVerify = true, PiConfig? pi = null, int maxVerifyRepairs = 0,
            int? maxNewTasksPerReplan = null, int? maxReplacedTasksPerRun = null)
        {
            seed?.Invoke(Store);
            var config = new FactoryConfig
            {
                AgentBackend = pi is null ? AgentBackends.ClaudeCode : AgentBackends.Pi,
                Pi = pi,
                MaxActiveRuns = maxActiveRuns,
                MaxAttempts = maxAttempts,
                // Existing attempt/replan tests exercise exhausted verification without inner repair passes.
                MaxVerifyRepairs = maxVerifyRepairs,
                Models = new() { ["summarise"] = "haiku", ["implement"] = "sonnet" },
                Repos = new()
                {
                    ["r"] = new RepoConfig { Path = RepoPath, BaseBranch = "main", Verify = [.. verify ?? []], Review = review,
                        Investigate = investigate, ExternalDependencies = dependencies, SelfVerify = selfVerify,
                        MaxAcceptanceCriteria = maxAcceptanceCriteria ?? new RepoConfig().MaxAcceptanceCriteria },
                },
            };
            // No re-plan unless a test asks for one: a failed task then fails the run with today's reasons.
            // Null keeps the factory's default.
            if (maxReplans is { } replans) config = config with { MaxReplans = replans };
            if (maxTasks is { } tasks) config = config with { MaxTasks = tasks };
            if (maxNewTasksPerReplan is { } cap) config = config with { MaxNewTasksPerReplan = cap };
            if (maxReplacedTasksPerRun is { } replaced) config = config with { MaxReplacedTasksPerRun = replaced };
            if (reviewModel is not null) config.Models["review"] = reviewModel;
            if (usageLimitWaitMinutes is { } wait) config = config with { UsageLimitWaitMinutes = wait };
            if (reviewers is not null) config = config with { Reviewers = reviewers };
            if (maxReviewRounds is { } rounds) config = config with { MaxReviewRounds = rounds };
            Config = config;
            // Without a rules folder the location is a folder that does not exist and is not explicit: no rules.
            var rules = rulesFolder is null
                ? new RulesLocation(Path.Combine(_workRoot, "rules"), false)
                : new RulesLocation(rulesFolder, true);
            var store = wrapStore?.Invoke(Store) ?? Store;
            IPipelineSelector pipelines = steps is null
                ? new PipelineSelector(store, Workspaces, Config, WorktreeRoot, Commands, rules)
                : new FixedPipeline(steps);
            Scheduler = new RunScheduler(store, Runner, pipelines, Workspaces, Config, Notifier, _workRoot, onError, retryDelay, time, log, grader);
            _loop = startLoop ? Scheduler.RunLoopAsync(_cts.Token) : Task.CompletedTask;
        }

        public Task<Run> SubmitRepoRunAsync() => Scheduler.SubmitAsync("pbi:42", "title", "the PBI body", "r", RepoPath);

        public Task StopLoopAsync()
        {
            _cts.Cancel();
            return _loop;
        }

        public async ValueTask DisposeAsync()
        {
            await StopLoopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (Directory.Exists(_workRoot)) Directory.Delete(_workRoot, true);
        }
    }

    [Fact]
    public async Task Submitted_run_goes_queued_running_succeeded()
    {
        await using var h = new Harness();
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal([RunState.Queued, RunState.Running, RunState.Succeeded], h.Notifier.StatesOf(run.Id));
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("summarise", execution.Role);
        Assert.Equal("haiku", execution.Model);
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        Assert.Equal(11, execution.InputTokens);
        Assert.Equal(7, execution.OutputTokens);
        Assert.True(Directory.Exists(Path.Combine(h.WorkRoot, $"run-{run.Id}")));
        Assert.Equal(Path.Combine(h.WorkRoot, $"run-{run.Id}"), h.Runner.Calls[0].Request.WorkingDirectory);
    }

    [Fact]
    public async Task Runs_start_in_submission_order()
    {
        await using var h = new Harness();
        var a = await h.Scheduler.SubmitAsync("text", "a", "first");
        var b = await h.Scheduler.SubmitAsync("text", "b", "second");

        var first = await h.Runner.WaitForCallAsync(0);
        Assert.Contains("first", first.Request.Prompt);
        first.Complete(Ok);
        var second = await h.Runner.WaitForCallAsync(1);
        Assert.Contains("second", second.Request.Prompt);
        second.Complete(Ok);

        await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Succeeded);
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Succeeded);
    }

    [Fact]
    public async Task Only_MaxActiveRuns_run_at_once()
    {
        await using (var h = new Harness(maxActiveRuns: 1))
        {
            var a = await h.Scheduler.SubmitAsync("text", "a", "first");
            var b = await h.Scheduler.SubmitAsync("text", "b", "second");

            var first = await h.Runner.WaitForCallAsync(0);
            Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(a.Id))!.State);
            Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(b.Id))!.State);
            Assert.Single(h.Runner.Calls);

            first.Complete(Ok);
            var second = await h.Runner.WaitForCallAsync(1);
            await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Running);
            second.Complete(Ok);
            await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Succeeded);
        }

        await using (var h = new Harness(maxActiveRuns: 2))
        {
            var a = await h.Scheduler.SubmitAsync("text", "a", "first");
            var b = await h.Scheduler.SubmitAsync("text", "b", "second");

            var first = await h.Runner.WaitForCallAsync(0);
            var second = await h.Runner.WaitForCallAsync(1);
            Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(a.Id))!.State);
            Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(b.Id))!.State);
            first.Complete(Ok);
            second.Complete(Ok);
        }
    }

    [Fact]
    public async Task Agent_failure_fails_run_with_reason()
    {
        await using var h = new Harness();
        h.Runner.Handler = (_, _, _) => Task.FromResult(new AgentResult(false, "boom", 3, 2));

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Contains("boom", stored.FailureReason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Equal("boom", execution.Error);
    }

    [Fact]
    public async Task Agent_exception_fails_run_and_loop_continues()
    {
        await using var h = new Harness();
        h.Runner.Handler = (_, index, _) =>
            index == 0 ? throw new InvalidOperationException("kaput") : Task.FromResult(Ok);

        var a = await h.Scheduler.SubmitAsync("text", "a", "first");
        var b = await h.Scheduler.SubmitAsync("text", "b", "second");

        await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Succeeded);
        var failed = (await h.Store.GetRunAsync(a.Id))!;
        Assert.Equal(RunState.Failed, failed.State);
        Assert.Contains("kaput", failed.FailureReason);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await h.Store.ListExecutionsAsync(a.Id)).State);
    }

    [Fact]
    public async Task Output_is_stored_and_notified_in_order()
    {
        await using var h = new Harness();
        h.Runner.Handler = async (call, _, _) =>
        {
            await call.OnOutput(new AgentOutput("system", "one"));
            await call.OnOutput(new AgentOutput("text", "two"));
            await call.OnOutput(new AgentOutput("text", "three"));
            return Ok;
        };

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        var stored = await h.Store.ListOutputAsync(execution.Id);
        Assert.Equal(["summarise", "one", "two", "three"], stored.Select(o => o.Text));
        Assert.Equal([1, 2, 3, 4], stored.Select(o => o.Seq));
        var notified = h.Notifier.Outputs;
        Assert.Equal(["summarise", "one", "two", "three"], notified.Select(o => o.Output.Text));
        Assert.All(notified, o => Assert.Equal(run.Id, o.RunId));
    }

    [Fact]
    public async Task Held_queue_head_does_not_interrupt_active_run_or_block_the_next_run()
    {
        await using var h = new Harness();
        var active = await h.Scheduler.SubmitAsync("text", "active", "first");
        var first = await h.Runner.WaitForCallAsync(0);
        var held = await h.Scheduler.SubmitAsync("text", "held", "second");
        var other = await h.Scheduler.SubmitAsync("text", "other", "third");

        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.SetRunHeldAsync(active.Id, true));
        Assert.Null(await h.Scheduler.SetRunHeldAsync(999, true));
        Assert.Equal(held with { IsHeld = true }, await h.Scheduler.SetRunHeldAsync(held.Id, true));
        Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(active.Id))!.State);
        first.Complete(Ok);

        var second = await h.Runner.WaitForCallAsync(1);
        Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(other.Id))!.State);
        second.Complete(Ok);
        await h.Notifier.WaitForRunStateAsync(other.Id, RunState.Succeeded);
        Assert.Equal(RunState.Succeeded, (await h.Store.GetRunAsync(active.Id))!.State);
        Assert.Equal(held with { IsHeld = true }, await h.Store.GetRunAsync(held.Id));
        Assert.Empty(await h.Store.ListExecutionsAsync(held.Id));

        Assert.Equal(held, await h.Scheduler.SetRunHeldAsync(held.Id, false));
        var third = await h.Runner.WaitForCallAsync(2);
        third.Complete(Ok);
        await h.Notifier.WaitForRunStateAsync(held.Id, RunState.Succeeded);
    }

    [Fact]
    public async Task Stop_queued_run()
    {
        await using var h = new Harness();
        var a = await h.Scheduler.SubmitAsync("text", "a", "first");
        var b = await h.Scheduler.SubmitAsync("text", "b", "second");
        var first = await h.Runner.WaitForCallAsync(0);

        Assert.True(await h.Scheduler.StopAsync(b.Id));

        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(b.Id))!.State);
        Assert.Equal([RunState.Queued, RunState.Stopped], h.Notifier.StatesOf(b.Id));
        first.Complete(Ok);
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Succeeded);
        Assert.Single(h.Runner.Calls);
        Assert.Empty(await h.Store.ListExecutionsAsync(b.Id));
    }

    [Fact]
    public async Task Stop_running_run_cancels_agent()
    {
        await using var h = new Harness();
        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        var call = await h.Runner.WaitForCallAsync(0);

        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.True(call.SawCancellation);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).State);
    }

    [Fact]
    public async Task Stop_finished_or_unknown_returns_false()
    {
        await using var h = new Harness();
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);
        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.False(await h.Scheduler.StopAsync(run.Id));
        Assert.False(await h.Scheduler.StopAsync(9999));
    }

    [Fact]
    public async Task Loop_start_fails_interrupted_runs()
    {
        Run interrupted = null!, queued = null!;
        await using var h = new Harness(seed: store =>
        {
            interrupted = store.SeedRun("old", "old body", RunState.Running);
            store.SeedExecution(interrupted.Id, "summarise", "summarise", "haiku");
            queued = store.SeedRun("new", "new body", RunState.Queued);
        }, startLoop: false);
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));

        await h.Notifier.WaitForRunStateAsync(queued.Id, RunState.Succeeded);

        var failed = (await h.Store.GetRunAsync(interrupted.Id))!;
        Assert.Equal(RunState.Failed, failed.State);
        Assert.Equal("factory restarted", failed.FailureReason);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await h.Store.ListExecutionsAsync(interrupted.Id)).State);
    }

    [Fact]
    public async Task Tampered_snapshot_fails_run()
    {
        Run tampered = null!;
        await using var h = new Harness(seed: store => tampered = store.SeedTamperedRun("bad", "body"));

        await h.Notifier.WaitForRunStateAsync(tampered.Id, RunState.Failed);

        Assert.Equal("PBI snapshot hash mismatch", (await h.Store.GetRunAsync(tampered.Id))!.FailureReason);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task Two_stages_run_in_order_and_second_skipped_after_failure()
    {
        IReadOnlyList<IStep> steps = [new TestStep("first", "summarise"), new TestStep("second", "implement")];
        await using var h = new Harness(steps: steps);
        h.Runner.Handler = (_, index, _) =>
            Task.FromResult(index == 2 ? new AgentResult(false, "stage one broke", 0, 0) : Ok);

        var good = await h.Scheduler.SubmitAsync("text", "good", "body");
        await h.Notifier.WaitForRunStateAsync(good.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(good.Id);
        Assert.Equal(["first", "second"], executions.Select(e => e.Stage));
        Assert.Equal(["haiku", "sonnet"], executions.Select(e => e.Model));
        Assert.Equal(["summarise", "implement"], h.Runner.Calls.Select(c => c.Request.Role));

        var bad = await h.Scheduler.SubmitAsync("text", "bad", "body");
        await h.Notifier.WaitForRunStateAsync(bad.Id, RunState.Failed);

        Assert.Equal(3, h.Runner.Calls.Count);
        Assert.Equal("first", Assert.Single(await h.Store.ListExecutionsAsync(bad.Id)).Stage);
        Assert.Contains("stage one broke", (await h.Store.GetRunAsync(bad.Id))!.FailureReason);
    }

    [Theory]
    [InlineData("", "body")]
    [InlineData("  ", "body")]
    [InlineData("title", "")]
    [InlineData("title", "   ")]
    public async Task Submit_rejects_empty_title_or_text(string title, string text)
    {
        await using var h = new Harness(startLoop: false);

        await Assert.ThrowsAsync<ArgumentException>(() => h.Scheduler.SubmitAsync("text", title, text));
        Assert.Empty(await h.Store.ListRunsAsync());
    }

    [Fact]
    public void Prompt_contains_snapshot_text()
    {
        var run = new Run(1, "text", "t", PbiSnapshot.Create("the PBI body"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null);

        var prompt = new SummariseStep().BuildPrompt(new RunContext(run, @"C:\work\run-1"), []);

        Assert.Contains("<pbi>", prompt);
        Assert.Contains("the PBI body", prompt);
        Assert.Contains("</pbi>", prompt);
        Assert.Contains("at most five lines", prompt);
        Assert.Contains("acceptance criteria", prompt);
        Assert.True(prompt.IndexOf("the PBI body", StringComparison.Ordinal) > prompt.IndexOf("<pbi>", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Throwing_notifier_does_not_fail_run()
    {
        await using var h = new Harness();
        h.Notifier.Throws = true;
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(RunState.Succeeded, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Loop_cancellation_stops_running_and_leaves_queued()
    {
        await using var h = new Harness();
        var a = await h.Scheduler.SubmitAsync("text", "a", "first");
        var b = await h.Scheduler.SubmitAsync("text", "b", "second");
        var call = await h.Runner.WaitForCallAsync(0);

        await h.StopLoopAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(call.SawCancellation);
        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(a.Id))!.State);
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(b.Id))!.State);
        Assert.Single(h.Runner.Calls);
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("throw")]
    [InlineData("succeed")]
    public async Task Stop_wins_when_runner_does_not_throw_cancellation(string behaviour)
    {
        await using var h = new Harness();
        h.Runner.Handler = async (_, _, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
            }
            return behaviour switch
            {
                "fail" => new AgentResult(false, "claude exited with code -1", 0, 0),
                "throw" => throw new InvalidOperationException("process killed"),
                _ => Ok,
            };
        };

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Runner.WaitForCallAsync(0);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).State);
    }

    [Fact]
    public async Task Stop_after_last_stage_returned_still_ends_Stopped()
    {
        await using var h = new Harness();
        h.Runner.Handler = async (_, _, _) =>
        {
            Assert.True(await h.Scheduler.StopAsync(1));
            return Ok;
        };

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Failed_pass_is_retried_without_new_wake_and_reported()
    {
        var errors = new List<string>();
        FlakyRunStore flaky = null!;
        await using var h = new Harness(
            startLoop: false,
            wrapStore: inner => flaky = new FlakyRunStore(inner),
            onError: (context, _) => { lock (errors) errors.Add(context); },
            retryDelay: TimeSpan.FromMilliseconds(10));
        flaky.FailListRunsTimes(1);
        var queued = h.Store.SeedRun("q", "body", RunState.Queued);
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        var loop = h.Scheduler.RunLoopAsync(h.LoopToken);
        h.AttachLoop(loop);
        await h.Notifier.WaitForRunStateAsync(queued.Id, RunState.Succeeded);

        lock (errors) Assert.Single(errors);
    }

    [Fact]
    public async Task Failure_recording_final_state_reaches_onError()
    {
        var reported = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        FlakyRunStore flaky = null!;
        await using var h = new Harness(
            wrapStore: inner => flaky = new FlakyRunStore(inner),
            onError: (context, ex) => reported.TrySetResult(context + ": " + ex.Message));
        flaky.FailSetStateTo = RunState.Stopped;

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        var call = await h.Runner.WaitForCallAsync(0);
        await h.Scheduler.StopAsync(run.Id);

        var message = await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Contains("cannot write state", message);
        Assert.True(call.SawCancellation);
    }

    [Fact]
    public async Task Throwing_onError_is_swallowed()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(
            startLoop: false,
            wrapStore: inner => flaky = new FlakyRunStore(inner),
            onError: (_, _) => throw new InvalidOperationException("sink broke"),
            retryDelay: TimeSpan.FromMilliseconds(10));
        flaky.FailListRunsTimes(1);
        var queued = h.Store.SeedRun("q", "body", RunState.Queued);
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(queued.Id, RunState.Succeeded);
    }

    private const string NoChangesSummary = "The agent finished without changing any file.";

    [Fact]
    public async Task A_run_without_a_repository_runs_only_summarise_with_no_tools()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("summarise", execution.Stage);
        var request = Assert.Single(h.Runner.Requests);
        Assert.Equal("summarise", request.Role);
        Assert.Equal(ToolProfile.None, request.Tools);
        Assert.DoesNotContain("<rules>", request.Prompt);
        Assert.Null(await h.Store.GetRuleSnapshotAsync(run.Id));
        var receipt = Assert.Single(await h.Store.ListRequestPoliciesAsync(run.Id));
        Assert.Equal(execution.Id, receipt.ExecutionId);
        Assert.True(receipt.Prepared);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
        Assert.Null(receipt.PolicyRevision);
        Assert.Empty(receipt.IncludedRules!);
        Assert.Empty(h.Workspaces.Calls);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.Repo);
        Assert.Null(stored.Branch);
        var header = (await h.Store.ListOutputAsync(execution.Id))[0];
        Assert.Equal(("system", "summarise"), (header.Kind, header.Text));
        Assert.True(Directory.Exists(Path.Combine(h.WorkRoot, $"run-{run.Id}")));
    }

    [Fact]
    public async Task A_step_without_checks_runs_once_whatever_MaxAttempts_is()
    {
        await using var h = new Harness(maxAttempts: 5);
        h.Runner.Script(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(1, Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).Attempt);
        Assert.Single(h.Runner.Calls);
    }

    [Fact]
    public async Task A_repository_run_prepares_implements_and_commits()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [["a.cs", "b.cs"]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "commit"], executions.Select(e => e.Stage));
        Assert.Equal(["factory", "factory", "investigate", "implement", "factory"], executions.Select(e => e.Role));
        Assert.Equal(["", "", "sonnet", "sonnet", ""], executions.Select(e => e.Model));
        Assert.Equal([1, 1, 1, 1, 1], executions.Select(e => e.Attempt));
        Assert.All(executions, e => Assert.Equal(ExecutionState.Succeeded, e.State));

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Succeeded, stored.State);
        Assert.Equal("r", stored.Repo);
        Assert.Equal("cfactory/run-1", stored.Branch);
        Assert.EndsWith(@"\run-1", stored.WorktreePath);
        Assert.Equal(Path.Combine(h.WorktreeRoot, "run-1"), stored.WorktreePath);
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);
        Assert.Equal(["a.cs", "b.cs"], stored.ChangedFiles);

        var request = Assert.Single(h.Runner.Requests);
        Assert.Equal("implement", request.Role);
        Assert.Equal(ToolProfile.WorktreeEdit, request.Tools);
        Assert.Equal(stored.WorktreePath, request.WorkingDirectory);
        Assert.Contains("the PBI body", request.Prompt);
        Assert.DoesNotContain("remove", h.Workspaces.Calls);
        Assert.False(Directory.Exists(Path.Combine(h.WorkRoot, $"run-{run.Id}")));
    }

    [Fact]
    public async Task No_changes_gives_feedback_and_ends_the_step_without_another_attempt()
    {
        // An agent that found nothing to change is not asked again: a retry pushes it towards an invented change.
        await using var h = new Harness(maxAttempts: 3);
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [[], ["a.cs"]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Step 'implement' stopped after attempt 1: {NoChangesSummary}", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var implement = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.Equal(1, implement.Attempt);
        Assert.Equal(ExecutionState.Failed, implement.State);
        Assert.Equal(NoChangesSummary, implement.Error);

        var (step, feedback) = Assert.Single(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Equal("implement", step);
        Assert.Equal(1, feedback.Attempt);
        Assert.Equal("implement", feedback.Source);
        Assert.Equal("no-changes", feedback.Reason);
        Assert.Equal(NoChangesSummary, feedback.Summary);
        Assert.Equal("", feedback.Details);
        Assert.Empty(feedback.ChangedFiles);

        Assert.Single(h.Runner.Requests);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_attempt_that_leaves_the_worktree_as_the_rejected_attempt_left_it_ends_the_step()
    {
        // The worktree is still dirty from attempt 1, so it is never empty: only the snapshot shows attempt 2 did nothing.
        await using var h = new Harness(maxAttempts: 3, verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));
        h.Workspaces.Snapshots = ["tree-1", "tree-1"];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Step 'implement' stopped after attempt 2: {NoChangesCheck.UnchangedSummary}",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(2, h.Runner.Calls.Count);
        // Verify ran for attempt 1 only: the unchanged attempt is rejected before any command.
        Assert.Equal([Build], h.Commands.CommandLines);
        var feedback = (await h.Store.ListFeedbackAsync(run.Id, "implement")).Select(f => f.Feedback).ToList();
        Assert.Equal(["exit-code", "no-changes"], feedback.Select(f => f.Reason));
        Assert.Equal(["a.cs"], feedback[1].ChangedFiles);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
    }

    [Fact]
    public async Task An_attempt_that_changes_the_worktree_again_is_checked_as_before()
    {
        await using var h = new Harness(maxAttempts: 3, verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));
        h.Workspaces.Snapshots = ["tree-1", "tree-2", "tree-3"];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' did not succeed after 3 attempts: build failed with exit code 1.",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(3, h.Runner.Calls.Count);
    }

    [Fact]
    public async Task A_verify_repair_that_changes_nothing_is_not_an_unchanged_attempt()
    {
        // The repair pass is checked inside the same attempt: its snapshot is not compared with that attempt's own.
        await using var h = new Harness(maxAttempts: 1, verify: BuildAndTest, maxVerifyRepairs: 1);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));
        h.Workspaces.Snapshots = ["tree-1", "tree-1"];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' did not succeed after 1 attempts: build failed with exit code 1.",
            (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    [Fact]
    public async Task Attempts_used_up_fails_the_run_with_the_last_summary()
    {
        await using var h = new Harness(maxAttempts: 2, verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Step 'implement' did not succeed after 2 attempts: build failed with exit code 1.", stored.FailureReason);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "implement"], executions.Select(e => e.Stage));
        Assert.Equal(2, (await h.Store.ListFeedbackAsync(run.Id, "implement")).Count);
        Assert.Equal(2, h.Runner.Calls.Count);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
    }

    [Fact]
    public async Task An_agent_error_is_not_retried()
    {
        await using var h = new Harness();
        h.Runner.Script(new AgentResult(false, "boom", 1, 2));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var implement = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.Equal(ExecutionState.Failed, implement.State);
        Assert.Equal("boom", implement.Error);
        Assert.Equal("Step 'implement' failed: boom", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Single(h.Runner.Calls);
    }

    [Fact]
    public async Task A_failed_prepare_fails_the_run_before_any_agent_runs()
    {
        const string message = "Branch 'cfactory/run-1' already exists in 'r'.";
        await using var h = new Harness();
        h.Workspaces.Throws["create"] = new WorkspaceException(message);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Contains(message, stored.FailureReason);
        Assert.Equal($"Step 'prepare-workspace' failed: {message}", stored.FailureReason);
        Assert.Null(stored.Branch);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace"], executions.Select(e => e.Stage));
        var execution = executions[1];
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Equal(message, execution.Error);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task A_failed_commit_fails_the_run_and_keeps_the_worktree()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.Throws["commit"] = new WorkspaceException("workspace tampered: the .git file changed.");

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Step 'commit' failed: workspace tampered: the .git file changed.", stored.FailureReason);
        Assert.Null(stored.CommitSha);
        Assert.NotNull(stored.WorktreePath);
        Assert.DoesNotContain("remove", h.Workspaces.Calls);
        Assert.Equal(ExecutionState.Failed, (await h.Store.ListExecutionsAsync(run.Id)).Last().State);
    }

    [Fact]
    public async Task Stop_during_prepare_ends_stopped()
    {
        await using var h = new Harness();
        h.Workspaces.Delays["create"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("create");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Stopped, executions[1].State);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task Stop_during_a_check_ends_stopped()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.Delays["changed"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("changed");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.Null((await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var implement = (await h.Store.ListExecutionsAsync(run.Id)).Last();
        Assert.Equal("implement", implement.Stage);
        Assert.Equal(ExecutionState.Stopped, implement.State);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Single(h.Runner.Calls);
    }

    [Fact]
    public async Task Stop_during_commit_ends_stopped()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.Delays["commit"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("commit");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Null(stored.CommitSha);
        var commit = (await h.Store.ListExecutionsAsync(run.Id)).Last();
        Assert.Equal("commit", commit.Stage);
        Assert.Equal(ExecutionState.Stopped, commit.State);
    }

    [Fact]
    public async Task Each_execution_starts_with_a_header_line()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [["a.cs"]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var outputs = new List<IReadOnlyList<OutputEvent>>();
        foreach (var execution in executions) outputs.Add(await h.Store.ListOutputAsync(execution.Id));

        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement, attempt 1 of 3", "commit"], outputs.Select(o => o[0].Text));
        Assert.All(outputs, o => Assert.Equal("system", o[0].Kind));
        var worktree = Path.Combine(h.WorktreeRoot, "run-1");
        Assert.Equal($"Worktree {worktree} on branch cfactory/run-1 from main", outputs[1][1].Text);
        Assert.Equal($"Committed {h.Workspaces.CommitSha} (1 files)", outputs[4][1].Text);
    }

    [Fact]
    public async Task The_dashboard_is_told_when_the_run_gains_a_branch_and_a_commit()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var changes = h.Notifier.Runs.Where(r => r.Id == run.Id).ToList();
        var withBranch = changes.FindIndex(r => r.Branch == "cfactory/run-1" && r.CommitSha is null);
        var withCommit = changes.FindIndex(r => r.CommitSha == h.Workspaces.CommitSha);
        Assert.True(withBranch >= 0, "no RunChanged carried the branch before the commit");
        Assert.True(withCommit > withBranch, "no later RunChanged carried the commit");
    }
    private static async Task AssertNoExecutionRunningAsync(InMemoryRunStore store, long runId)
    {
        var executions = await store.ListExecutionsAsync(runId);
        Assert.NotEmpty(executions);
        Assert.All(executions, e => Assert.NotEqual(ExecutionState.Running, e.State));
    }

    [Fact]
    public async Task A_store_failure_writing_an_agent_header_fails_the_run_and_finishes_the_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Script(Ok);
        flaky.FailAppendOutputTimes(1);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'summarise' failed: cannot append output", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).State);
    }

    [Fact]
    public async Task An_agent_failure_whose_first_finish_write_fails_still_finishes_the_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Script(new AgentResult(false, "usage limit", 2, 1));
        flaky.FailFirstFinishOfEachExecution = true;

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'summarise' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Equal("usage limit", execution.Error);
    }

    [Fact]
    public async Task A_store_failure_writing_a_factory_header_fails_the_run_and_finishes_the_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        flaky.FailAppendOutputTimes(1);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        // load-rules is the first factory step of a repository run: its header is the first line written.
        Assert.Equal("Step 'load-rules' failed: cannot append output", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).State);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task A_store_failure_listing_feedback_fails_the_run_and_finishes_the_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Script(Ok);
        flaky.FailListFeedback = true;

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' failed: cannot list feedback", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task A_store_failure_adding_feedback_fails_the_run_and_finishes_the_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [[]];
        flaky.FailAddFeedback = true;

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'implement' failed: cannot add feedback", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
        Assert.Single(h.Runner.Calls);
    }

    [Fact]
    public async Task Stop_while_the_last_rejection_is_recorded_ends_stopped()
    {
        FlakyRunStore flaky = null!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var h = new Harness(maxAttempts: 1, wrapStore: inner => flaky = new FlakyRunStore(inner));
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [[]];
        flaky.HoldAddFeedback = release.Task;

        var run = await h.SubmitRepoRunAsync();
        await flaky.FeedbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        release.SetResult();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stored.State);
        Assert.Null(stored.FailureReason);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    private const string Tampered = "workspace tampered: the worktree's .git file was changed.";

    [Fact]
    public async Task Tampering_found_before_the_next_attempt_fails_the_run_without_starting_the_agent()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));
        h.Workspaces.ThrowsOnCall["verify"] = (2, new WorkspaceException(Tampered));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Step 'implement' failed: {Tampered}", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Single(h.Runner.Calls);
        Assert.Equal(1, Assert.Single(await h.Store.ListFeedbackAsync(run.Id)).Feedback.Attempt);
        var implements = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement").ToList();
        Assert.Equal([1, 2], implements.Select(e => e.Attempt));
        Assert.Equal([ExecutionState.Failed, ExecutionState.Failed], implements.Select(e => e.State));
        Assert.Equal(Tampered, implements[1].Error);
        Assert.Equal(["create", "verify", "changed", "verify"], h.Workspaces.Calls);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task The_workspace_is_verified_before_the_first_attempt()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.ThrowsOnCall["verify"] = (1, new WorkspaceException(Tampered));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Step 'implement' failed: {Tampered}", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Empty(h.Runner.Calls);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
    }

    [Fact]
    public async Task Stop_while_the_workspace_is_verified_ends_stopped()
    {
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.Delays["verify"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("verify");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.Null((await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var implement = (await h.Store.ListExecutionsAsync(run.Id)).Last();
        Assert.Equal("implement", implement.Stage);
        Assert.Equal(ExecutionState.Stopped, implement.State);
        Assert.Empty(h.Runner.Calls);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task Tampering_reported_by_the_check_fails_the_run_without_another_attempt()
    {
        const string nested = "workspace tampered: a nested git repository was found at 'sub/.git'.";
        await using var h = new Harness();
        h.Runner.Script(Ok);
        h.Workspaces.Throws["changed"] = new WorkspaceException(nested);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal($"Step 'implement' failed: {nested}", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Single(h.Runner.Calls);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        var implement = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.Equal(ExecutionState.Failed, implement.State);
        Assert.Equal(nested, implement.Error);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
    }

    [Fact]
    public async Task Feedback_details_carry_the_attempts_text_and_errors()
    {
        await using var h = new Harness();
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0)
            {
                await call.OnOutput(new AgentOutput("text", "I could not find the file"));
                await call.OnOutput(new AgentOutput("tool", "Read: {\"file_path\":\"x.cs\"}"));
                await call.OnOutput(new AgentOutput("error", "Tool error: denied"));
            }
            return Ok;
        };
        h.Workspaces.ChangedFiles = [[]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        // What the agent said is kept with the run: it is the only explanation of why nothing changed.
        var feedback = Assert.Single(await h.Store.ListFeedbackAsync(run.Id)).Feedback;
        Assert.Equal("text: I could not find the file\nerror: Tool error: denied", feedback.Details);
    }

    private sealed class WritingCheck : IAttemptCheck
    {
        public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt,
            IAttemptServices services, CancellationToken ct)
        {
            await services.WriteAsync("check", $"checked attempt {attempt.Number} with {attempt.Output.Count} output lines");
            return null;
        }
    }

    private sealed class CheckedStep : IAgentStep
    {
        public string Name => "checked";
        public string Role => "summarise";
        public ToolProfile Tools => ToolProfile.None;
        public IReadOnlyList<IAttemptCheck> Checks { get; } = [new WritingCheck()];
        public string BuildPrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts) => context.Run.Snapshot.Text;
        public IReadOnlyList<string> Notes(RunContext context) => [];
    }

    [Fact]
    public async Task A_line_a_check_writes_appears_in_the_attempts_output()
    {
        await using var h = new Harness(steps: [new CheckedStep()]);
        h.Runner.Handler = async (call, _, _) =>
        {
            await call.OnOutput(new AgentOutput("text", "done"));
            return Ok;
        };

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        var output = await h.Store.ListOutputAsync(execution.Id);
        Assert.Equal(
            [("system", "checked, attempt 1 of 3"), ("text", "done"), ("check", "checked attempt 1 with 1 output lines")],
            output.Select(o => (o.Kind, o.Text)));
    }
}
