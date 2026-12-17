using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Fact]
    public async Task Ordinary_repair_and_review_do_not_write_history()
    {
        await using var h = new Harness(verify: BuildAndTest, review: true, maxAttempts: 1, maxVerifyRepairs: 1);
        h.Store.FailPassHistoryWrites = true;
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        Answer(h, Investigation("Only task"), (call, _, _) => Task.FromResult(call.Request.Role == "review" ? (IsFinalReview(call.Request) ? FinalApprove : Approve) : Ok));
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Single(await h.Store.ListStoredFeedbackAsync(run.Id));
        Assert.NotEmpty(RequestsOf(h, "review"));
    }

    [Fact]
    public async Task Terminal_verification_rejection_leaves_no_persisted_history()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 1, maxVerifyRepairs: 0);
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        h.Runner.Script(new AgentResult(true, null, 0, 0, "completed pass"));
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.Null(await h.Store.GetPassHistoryAsync(run.Id, execution.Task));
        Assert.Single(await h.Store.ListStoredFeedbackAsync(run.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Limited_repair_does_not_restore_its_dispatched_allowance_after_resume(bool restart)
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 1,
            maxVerifyRepairs: 1, time: time);
        h.Runner.Script(Ok, Limited(), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "first failure"), FakeCommand.Fail(1, "still failing"));
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        if (restart)
        {
            await h.StopLoopAsync();
            var rules = new RulesLocation(Path.Combine(h.WorkRoot, "rules"), false);
            var scheduler = new RunScheduler(h.Store, h.Runner,
                new PipelineSelector(h.Store, h.Workspaces, h.Config, h.WorktreeRoot, h.Commands, rules),
                h.Workspaces, h.Config, h.Notifier, h.WorkRoot, null, null, time, null);
            using var cts = new CancellationTokenSource();
            var loop = scheduler.RunLoopAsync(cts.Token);
            try
            {
                await SettleAsync();
                time.Advance(TimeSpan.FromMinutes(30));
                await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            }
            finally { cts.Cancel(); await loop; }
        }
        else
        {
            time.Advance(TimeSpan.FromMinutes(30));
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        }

        var repairs = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement-repair").ToArray();
        Assert.Equal(ExecutionState.Limited, Assert.Single(repairs).State);
        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.Equal([Build, Build], h.Commands.CommandLines);
        Assert.Empty(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task Limited_review_resumes_with_latest_completed_repair_history()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, review: true, maxAttempts: 1,
            maxVerifyRepairs: 1, time: time);
        var implementations = 0;
        var reviews = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement")
            {
                var pass = implementations++;
                h.Workspaces.ChangedFiles = [[pass == 0 ? "initial.cs" : "repair.cs"]];
                return Task.FromResult(new AgentResult(true, null, 0, 0, pass == 0 ? "initial answer" : "repair answer"));
            }
            if (call.Request.Role == "review")
                return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove : reviews++ == 0 ? Limited() : Approve);
            return Task.FromResult(Ok);
        });
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass(), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var requests = RequestsOf(h, "implement");
        Assert.Equal(2, requests.Count);
        Assert.Equal(3, h.Commands.CommandLines.Count(c => c == Build));
        var resumed = RequestsOf(h, "review").Where(r => !IsFinalReview(r)).Last();
        Assert.Contains("Factory command outcomes for this candidate", resumed.Prompt);
        Assert.DoesNotContain("compiler failure", resumed.Prompt);
        Assert.Equal(ToolProfile.WorktreeRead, resumed.Tools);
        Assert.All((await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement"), e => Assert.Equal(1, e.Attempt));
        Assert.Single(await h.Store.ListStoredFeedbackAsync(run.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failed_pause_or_operator_stop_discards_task_handoff(bool failPause)
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2, maxVerifyRepairs: 0, time: time);
        h.Store.FailPause = failPause;
        Answer(h, Investigation("Only task"), (_, index, _) => Task.FromResult(index == 0 ? Ok : Limited()));
        h.Commands.On(Build, FakeCommand.Fail(1));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, failPause ? RunState.Failed : RunState.Paused);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement" && e.State == ExecutionState.Limited);
        Assert.NotNull(execution.Task);
        if (!failPause)
        {
            Assert.NotNull(await h.Store.GetPassHistoryAsync(run.Id, execution.Task));
            Assert.True(await h.Scheduler.StopAsync(run.Id));
        }
        Assert.Null(await h.Store.GetPassHistoryAsync(run.Id, execution.Task));
    }

    [Fact]
    public async Task History_save_failure_does_not_replace_pause_or_lose_in_memory_retry()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2, maxVerifyRepairs: 0, time: time);
        h.Store.FailPassHistoryWrites = true;
        Answer(h, Investigation("Only task"), (_, index, _) => Task.FromResult(index switch
        {
            0 => new AgentResult(true, null, 0, 0, "first answer"), 1 => Limited(), _ => Ok
        }));
        h.Commands.On(Build, FakeCommand.Fail(1), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        using var history = History(RequestsOf(h, "implement")[2].Prompt);
        Assert.Equal("first answer", history.RootElement.GetProperty("finalText").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restarted_scheduler_restores_history_after_limited_retry(bool failCleanup)
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2,
            maxVerifyRepairs: 0, time: time);
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        Answer(h, Investigation("Only task"), (_, index, _) => Task.FromResult(index switch
        {
            0 => new AgentResult(true, null, 0, 0, "completed pass"),
            1 => Limited(),
            _ => Ok,
        }));
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        var limitedExecution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id),
            e => e.Stage == "implement" && e.State == ExecutionState.Limited);
        Assert.NotNull(limitedExecution.Task);
        Assert.NotNull(await h.Store.GetPassHistoryAsync(run.Id, limitedExecution.Task));
        await h.StopLoopAsync();
        h.Store.FailPassHistoryWrites = failCleanup;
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
        var requests = RequestsOf(h, "implement");
        Assert.Equal(3, requests.Count);
        Assert.DoesNotContain(HistoryStart, requests[0].Prompt);
        using var history = History(requests[2].Prompt);
        Assert.Equal("completed pass", history.RootElement.GetProperty("finalText").GetString());
        Assert.Equal(new[] { "pass.cs" }, history.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
        Assert.Contains("compiler failure", requests[2].Prompt);
        Assert.Contains("Continue from the existing workspace, not by replaying completed edits", requests[2].Prompt);
        Assert.Contains("Prior checks do not prove the current candidate", requests[2].Prompt);
        Assert.Equal(new[] { 1, 2, 2 }, (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement").Select(e => e.Attempt));
        if (!failCleanup) Assert.Null(await h.Store.GetPassHistoryAsync(run.Id, limitedExecution.Task));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Limited_successor_preserves_rejected_pass_history(bool repair)
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2,
            maxVerifyRepairs: repair ? 1 : 0, time: time);
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        h.Runner.Script(new AgentResult(true, null, 0, 0, "completed pass"), Limited(), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(repair ? 2 : 3, h.Runner.Requests.Count);
        Assert.DoesNotContain(HistoryStart, h.Runner.Requests[0].Prompt);
        foreach (var request in h.Runner.Requests.Skip(1))
        {
            using var history = History(request.Prompt);
            Assert.Equal("completed pass", history.RootElement.GetProperty("finalText").GetString());
            Assert.Equal(new[] { "pass.cs" }, history.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
            Assert.Contains("compiler failure", request.Prompt);
        }
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement").ToArray();
        Assert.Equal(repair ? new[] { 1, 1 } : new[] { 1, 2, 2 }, executions.Select(e => e.Attempt));
    }
}
