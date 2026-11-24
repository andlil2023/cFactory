using CFactory.Core;

namespace CFactory.Core.Tests;

public class RunSchedulerTests
{
    private static readonly AgentResult Ok = new(true, null, 11, 7);

    private sealed class TestStage(string name, string role) : IStage
    {
        public string Name { get; } = name;
        public string Role { get; } = role;
        public string BuildPrompt(Run run) => $"{Name}: {run.Snapshot.Text}";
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
        public RecordingNotifier Notifier { get; } = new();
        public RunScheduler Scheduler { get; }
        public string WorkRoot => _workRoot;

        public Harness(int maxActiveRuns = 1, IReadOnlyList<IStage>? stages = null, Action<InMemoryRunStore>? seed = null, bool startLoop = true,
            Func<IRunStore, IRunStore>? wrapStore = null, Action<string, Exception>? onError = null, TimeSpan? retryDelay = null)
        {
            seed?.Invoke(Store);
            var config = new FactoryConfig
            {
                MaxActiveRuns = maxActiveRuns,
                Models = new() { ["summarise"] = "haiku", ["implement"] = "sonnet" },
            };
            Scheduler = new RunScheduler(wrapStore?.Invoke(Store) ?? Store, Runner, stages ?? [new SummariseStage()], config, Notifier, _workRoot,
                onError, retryDelay);
            _loop = startLoop ? Scheduler.RunLoopAsync(_cts.Token) : Task.CompletedTask;
        }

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
        Assert.Equal(["one", "two", "three"], stored.Select(o => o.Text));
        Assert.Equal([1, 2, 3], stored.Select(o => o.Seq));
        var notified = h.Notifier.Outputs;
        Assert.Equal(["one", "two", "three"], notified.Select(o => o.Output.Text));
        Assert.All(notified, o => Assert.Equal(run.Id, o.RunId));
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
        });
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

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
        IReadOnlyList<IStage> stages = [new TestStage("first", "summarise"), new TestStage("second", "implement")];
        await using var h = new Harness(stages: stages);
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

        var prompt = new SummariseStage().BuildPrompt(run);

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
}
