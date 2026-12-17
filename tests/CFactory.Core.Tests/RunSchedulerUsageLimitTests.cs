using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

/// <summary>A usage limit pauses the run instead of failing it; it resumes at its time, on demand, or after a restart.</summary>
public partial class RunSchedulerTests
{
    private static readonly DateTimeOffset LimitNow = new(2025, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static AgentResult Limited(DateTimeOffset? resetsAt = null) =>
        new(false, "usage limit reached", 0, 0, null, true, resetsAt);

    private static async Task WaitForPausesAsync(Harness h, long runId, int count)
    {
        for (var i = 0; i < 500; i++)
        {
            if (h.Notifier.StatesOf(runId).Count(s => s == RunState.Paused) >= count) return;
            await Task.Delay(10);
        }
        throw new TimeoutException("run did not pause");
    }

    private static Task SettleAsync() => Task.Delay(250);

    private sealed class TimerCountingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
    {
        private int created;
        public int Created => Volatile.Read(ref created);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Increment(ref created);
            return base.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task The_resume_timer_exists_before_the_pause_is_published()
    {
        var time = new TimerCountingTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, time: time);
        Answer(h, Investigation("Only task"), (_, index, _) => Task.FromResult(index == 0 ? Limited() : Ok));
        var timersAtPause = -1;
        h.Notifier.OnRunChanged = r => { if (r.State == RunState.Paused) timersAtPause = time.Created; };
        var timersBefore = time.Created;

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);

        // A clock advanced as soon as the pause is visible must find the timer, or the run would never resume.
        Assert.True(timersAtPause > timersBefore, $"no timer when the pause was published ({timersAtPause} vs {timersBefore})");
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
    }

    [Fact]
    public async Task A_limited_task_pauses_the_run_and_the_step_is_repeated_in_the_same_worktree()
    {
        var time = new FakeTimeProvider(LimitNow);
        var lines = new List<string>();
        await using var h = new Harness(maxAttempts: 1, time: time, log: lines.Add);
        Answer(h, Investigation("First", "Second", "Third"),
            (_, index, _) => Task.FromResult(index == 1 ? Limited() : Ok));

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);

        var paused = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Paused, paused.State);
        Assert.Equal(LimitNow.AddMinutes(30), paused.ResumeAt);
        Assert.Contains($"usage limit: paused until {RunScheduler.FormatLocalTime(LimitNow.AddMinutes(30))}", Assert.Single(lines));
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Running, TaskState.Pending], tasks.Select(t => t.State));

        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var implement = executions.Where(e => e.Stage == "implement").ToList();
        Assert.Equal([ExecutionState.Succeeded, ExecutionState.Limited, ExecutionState.Succeeded, ExecutionState.Succeeded],
            implement.Select(e => e.State));
        Assert.Equal([1, 2, 2, 3], implement.Select(e => e.Task));
        Assert.All(implement, e => Assert.Equal(1, e.Attempt));
        var requests = RequestsOf(h, "implement");
        Assert.DoesNotContain(HistoryStart, requests[1].Prompt);
        Assert.DoesNotContain(HistoryStart, requests[2].Prompt);
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Single(executions, e => e.Stage == "prepare-workspace");
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "create"));
        Assert.Equal(3, h.Workspaces.CommitMessages.Count);
        Assert.Empty(await h.Store.ListStoredFeedbackAsync(run.Id));
        Assert.All(await h.Store.ListTasksAsync(run.Id), t => Assert.Equal(TaskState.Done, t.State));
    }

    [Fact]
    public async Task The_reset_time_plus_a_minute_is_the_resume_time()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(time: time);
        var reset = LimitNow.AddHours(2);
        h.Runner.Script(Limited(reset));

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await WaitForPausesAsync(h, run.Id, 1);

        Assert.Equal(reset.AddMinutes(1), (await h.Store.GetRunAsync(run.Id))!.ResumeAt);
    }

    [Fact]
    public async Task A_wait_value_below_one_minute_waits_one_minute()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(time: time, usageLimitWaitMinutes: 0);
        h.Runner.Script(Limited());

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await WaitForPausesAsync(h, run.Id, 1);

        Assert.Equal(LimitNow.AddMinutes(1), (await h.Store.GetRunAsync(run.Id))!.ResumeAt);
    }

    [Fact]
    public async Task A_limited_investigation_is_repeated_with_the_same_attempt()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, time: time);
        h.Runner.AnswersInvestigation = false;
        h.Runner.Handler = (call, index, _) => Task.FromResult(
            call.Request.Role == "investigate" ? (index == 0 ? Limited() : Investigation("Only")) : Ok);

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigations = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "investigate").ToList();
        Assert.Equal([ExecutionState.Limited, ExecutionState.Succeeded], investigations.Select(e => e.State));
        Assert.All(investigations, e => Assert.Equal(1, e.Attempt));
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "create"));
    }

    [Fact]
    public async Task A_limited_review_agent_pauses_the_run_and_is_repeated_with_the_same_attempt()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, review: true, time: time);
        var reviews = -1;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            return Task.FromResult(Interlocked.Increment(ref reviews) == 0 ? Limited() : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(run.Id))!.State);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var taskReviews = executions.Where(e => e.Stage == "review").ToList();
        Assert.Equal([ExecutionState.Limited, ExecutionState.Succeeded], taskReviews.Select(e => e.State));
        Assert.All(taskReviews, e => Assert.Equal(1, e.Attempt));
        Assert.All(executions.Where(e => e.Stage == "implement"), e => Assert.Equal(1, e.Attempt));
        Assert.Empty(await h.Store.ListStoredFeedbackAsync(run.Id));
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "create"));
    }

    [Fact]
    public async Task A_limited_replan_pauses_the_run_and_the_replan_is_repeated()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1, time: time);
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        AnswerReviewReplan(h, ThreeTasks, (index, _) => Task.FromResult(index == 0 ? Limited() : SplitInTwo),
            (_, _) => Task.FromResult(new AgentResult(true, null, 0, 0, "last pass")));

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);

        Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(TaskState.Running, (await h.Store.ListTasksAsync(run.Id))[1].State);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        var limited = Assert.Single(await ReplanExecutions(h.Store, run.Id));
        Assert.Equal(ExecutionState.Limited, limited.State);

        await h.StopLoopAsync();
        var rules = new RulesLocation(Path.Combine(h.WorkRoot, "rules"), false);
        var restarted = new RunScheduler(h.Store, h.Runner, new PipelineSelector(h.Store, h.Workspaces, h.Config, h.WorktreeRoot, h.Commands, rules),
            h.Workspaces, h.Config, h.Notifier, h.WorkRoot, null, null, time, null);
        using var cts = new CancellationTokenSource();
        var loop = restarted.RunLoopAsync(cts.Token);
        try
        {
            await SettleAsync();
            time.Advance(TimeSpan.FromMinutes(30));
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        }
        finally { cts.Cancel(); await loop; }

        var executions = await ReplanExecutions(h.Store, run.Id);
        Assert.Equal([ExecutionState.Limited, ExecutionState.Succeeded], executions.Select(e => e.State));
        Assert.All(executions, e => Assert.Equal(1, e.Attempt));
        Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "create"));
        var requests = RequestsOf(h, "implement");
        // Both repairs confirmed the same case. Resume the planner directly, never replay the last edit.
        Assert.Equal(3, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Task == 2 && e.Stage == "implement"));
        Assert.DoesNotContain(HistoryStart, requests[4].Prompt);
        foreach (var request in h.Runner.Requests.Where(IsReplan))
        {
            Assert.Contains("Do not retry the same strategy", request.Prompt);
            using var replanHistory = History(request.Prompt);
            Assert.Contains("last pass", replanHistory.RootElement.GetProperty("finalText").GetString());
            Assert.Equal(new[] { "pass.cs" }, replanHistory.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
        }
    }

    [Fact]
    public async Task After_a_restart_the_real_pipeline_reopens_the_worktree_and_continues_at_the_running_task()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, time: time);
        Answer(h, Investigation("First", "Second", "Third"), (_, index, _) => Task.FromResult(index == 1 ? Limited() : Ok));

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        await h.StopLoopAsync();
        Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(run.Id))!.State);
        var callsBefore = h.Runner.Calls.Count;

        var rules = new RulesLocation(Path.Combine(h.WorkRoot, "rules"), false);
        var restarted = new RunScheduler(h.Store, h.Runner, new PipelineSelector(h.Store, h.Workspaces, h.Config, h.WorktreeRoot, h.Commands, rules),
            h.Workspaces, h.Config, h.Notifier, h.WorkRoot, null, null, time, null);
        using var cts = new CancellationTokenSource();
        var loop = restarted.RunLoopAsync(cts.Token);
        try
        {
            await SettleAsync();
            Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(run.Id))!.State);
            Assert.Equal(callsBefore, h.Runner.Calls.Count);

            time.Advance(TimeSpan.FromMinutes(30));
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        }
        finally
        {
            cts.Cancel();
            await loop;
        }

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "create"));
        Assert.Equal(1, h.Workspaces.Calls.Count(c => c == "open"));
        Assert.Equal([1, 2, 2, 3], executions.Where(e => e.Stage == "implement").Select(e => e.Task));
        Assert.All(await h.Store.ListTasksAsync(run.Id), t => Assert.Equal(TaskState.Done, t.State));
    }

    [Fact]
    public async Task Two_limits_in_a_row_pause_the_run_twice()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(time: time);
        h.Runner.Handler = (_, index, _) => Task.FromResult(index < 2 ? Limited() : Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await WaitForPausesAsync(h, run.Id, 2);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal([ExecutionState.Limited, ExecutionState.Limited, ExecutionState.Succeeded],
            (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.State));
    }

    [Fact]
    public async Task While_a_run_is_paused_no_queued_run_starts()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxActiveRuns: 2, time: time);
        h.Runner.Handler = (_, index, _) => Task.FromResult(index == 0 ? Limited() : Ok);

        var a = await h.Scheduler.SubmitAsync("text", "a", "first");
        await WaitForPausesAsync(h, a.Id, 1);
        var b = await h.Scheduler.SubmitAsync("text", "b", "second");
        await SettleAsync();

        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(b.Id))!.State);
        Assert.Single(h.Runner.Calls);

        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Succeeded);
        await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Succeeded);
        Assert.Equal(3, h.Runner.Calls.Count);
    }

    [Fact]
    public async Task ResumeAsync_resumes_a_paused_run_at_once()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(time: time);
        h.Runner.Handler = (_, index, _) => Task.FromResult(index == 0 ? Limited() : Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await WaitForPausesAsync(h, run.Id, 1);
        var resumed = await h.Scheduler.ResumeAsync(run.Id);

        Assert.Equal(RunState.Running, resumed!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.ResumeAt);
    }

    [Fact]
    public async Task ResumeAsync_refuses_a_run_that_is_not_paused_and_ignores_an_unknown_run()
    {
        await using var h = new Harness();
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);
        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.ResumeAsync(run.Id));
        Assert.Null(await h.Scheduler.ResumeAsync(999));
    }

    [Fact]
    public async Task Stopping_a_paused_run_ends_it_stopped_and_it_does_not_resume()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(time: time);
        h.Runner.Handler = (_, index, _) => Task.FromResult(index == 0 ? Limited() : Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await WaitForPausesAsync(h, run.Id, 1);

        Assert.True(await h.Scheduler.StopAsync(run.Id));
        time.Advance(TimeSpan.FromHours(1));
        await SettleAsync();

        var stopped = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stopped.State);
        Assert.Null(stopped.ResumeAt);
        Assert.Single(h.Runner.Calls);
    }

    [Fact]
    public async Task A_paused_run_found_at_startup_resumes_at_its_time()
    {
        var time = new FakeTimeProvider(LimitNow);
        long id = 0;
        await using var h = new Harness(time: time, startLoop: false, steps: [new TestStep("work", "implement")], seed: store =>
        {
            id = store.SeedRun("t", "body", RunState.Running).Id;
            store.PauseRunAsync(id, LimitNow.AddMinutes(10)).GetAwaiter().GetResult();
        });
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await SettleAsync();
        var waiting = (await h.Store.GetRunAsync(id))!;
        Assert.Equal(RunState.Paused, waiting.State);
        Assert.Equal(LimitNow.AddMinutes(10), waiting.ResumeAt);
        Assert.Empty(h.Runner.Calls);

        time.Advance(TimeSpan.FromMinutes(10));
        await h.Notifier.WaitForRunStateAsync(id, RunState.Succeeded);
    }

    [Fact]
    public async Task An_overdue_paused_run_resumes_at_once_at_startup()
    {
        var time = new FakeTimeProvider(LimitNow);
        long id = 0;
        await using var h = new Harness(time: time, startLoop: false, steps: [new TestStep("work", "implement")], seed: store =>
        {
            id = store.SeedRun("t", "body", RunState.Running).Id;
            store.PauseRunAsync(id, LimitNow.AddMinutes(-5)).GetAwaiter().GetResult();
        });
        h.Runner.Handler = (_, _, _) => Task.FromResult(Ok);

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(id, RunState.Succeeded);
    }

    [Fact]
    public async Task The_automatic_resume_at_the_reset_time_records_no_intervention()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, time: time);
        Answer(h, Investigation("First", "Second"),
            (_, index, _) => Task.FromResult(index == 1 ? Limited() : Ok));

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Empty(await h.Store.ListInterventionsAsync(run.Id));
    }
}
