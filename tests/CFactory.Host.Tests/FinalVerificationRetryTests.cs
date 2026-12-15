using CFactory.Core;
using CFactory.Core.Tests;
using Harness = CFactory.Host.Tests.FinalVerificationSchedulerTests.Harness;

namespace CFactory.Host.Tests;

public sealed class FinalVerificationRetryTests
{
    private const string Test = "CFactory.Dashboard.Tests.RunDetailPageTests.Verification_start_survives_capped_log_and_resets_on_run_navigation";
    private static FakeCommand Failure => FakeCommand.Fail(1, $"  Failed {Test} [12 ms]", "Expected: 2000", "Actual:   0");

    [Fact]
    public async Task Reruns_entire_enrollment_before_review_and_publishes_warning_after_reopen()
    {
        await using var h = new Harness(true);
        await h.Open();
        h.Commands.On("check two", FakeCommand.Pass(), Failure, FakeCommand.Pass());
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.Equal(["check one", "check two", "check one", "check two", "check one", "check two"], h.Commands.CommandLines);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
        Assert.Single(h.Agents.Requests, r => r.Role == "implement");
        Assert.Single(h.Agents.Requests, r => r.Prompt.Contains("<final_verification>"));
        await h.Close();
        await h.Open();
        var attempts = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(attempts[0].Id, attempts[1].RetryOf);
        Assert.Equal(attempts[0].CandidateSha, attempts[1].CandidateSha);
        Assert.False(attempts[0].Completed);
        Assert.True(attempts[1].Completed);
        Assert.Equal(attempts[1].Id, (await h.Store.FindFinalVerificationPassAsync(run.Id, attempts[0].CandidateSha))!.Id);
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        var warning = Assert.Single(detail.FinalVerificationRetries);
        Assert.Equal(attempts[0].ExecutionId, warning.FailedExecutionId);
        Assert.Equal(attempts[1].ExecutionId, warning.RetryExecutionId);
        Assert.Equal("Succeeded", warning.RetryState);
        Assert.Equal([Test], warning.SuspectedFlakyTests);
        Assert.Empty(warning.RetryFailures);
        var pr = PullRequestDescription.Build(detail, "http://localhost/runs/1");
        Assert.Contains("suspected flaky tests", pr);
        Assert.Contains(Test, pr);
        Assert.DoesNotContain("PRIVATE_ENV", pr);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("build")]
    [InlineData("timeout")]
    [InlineData("no-exit")]
    [InlineData("dirty")]
    [InlineData("moved")]
    public async Task Nonqualifying_failure_never_launches_another_command(string mode)
    {
        await using var h = new Harness(false);
        h.Config = h.Config with { AutoFinalVerificationRetry = mode != "disabled" };
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Pass("Failed Earlier.Test [1 ms]"));
        h.Commands.On("check two", FakeCommand.Pass(), mode switch
        {
            "build" => FakeCommand.Fail(1, "error CS1002", "Failed! - Failed: 1"),
            "timeout" => FakeCommand.Timeout($"Failed {Test} [1 ms]"),
            "no-exit" => new FakeCommand(null, Failure.Lines),
            _ => Failure
        });
        h.Commands.OnRun = _ =>
        {
            if (h.Commands.Requests.Count != 4) return;
            if (mode == "dirty") h.Workspaces.Dirty = true;
            if (mode == "moved") h.Workspaces.Inner.CommitSha = "another-head";
        };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Equal(4, h.Commands.Requests.Count);
        Assert.Null(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).RetryOf);
        Assert.Empty((await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.FinalVerificationRetries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeat_failure_or_earlier_build_failure_is_not_a_flaky_pass(bool earlier)
    {
        await using var h = new Harness(false);
        await h.Open();
        if (earlier) h.Commands.On("check one", FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1, "build error"));
        h.Commands.On("check two", FakeCommand.Pass(), Failure);
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        var attempts = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(earlier ? "one" : "two", attempts[1].Outcomes.Last().Name);
        Assert.Null(await h.Store.FindFinalVerificationPassAsync(run.Id, attempts[0].CandidateSha));
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        Assert.Empty(Assert.Single(detail.FinalVerificationRetries).SuspectedFlakyTests);
        Assert.DoesNotContain("suspected flaky tests", PullRequestDescription.Build(detail, "url"));
    }

    [Fact]
    public async Task Interrupted_retry_stays_spent_on_reopen_and_manual_reverification()
    {
        await using var h = new Harness(false);
        await h.Open();
        h.Commands.On("check one", FakeCommand.Pass(), Failure, FakeCommand.Hold());
        var run = await h.Submit();
        h.Start();
        await h.Commands.WaitForCallAsync(3);
        var active = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(active[0].Id, active[1].RetryOf);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);
        await h.Close();
        h.Commands = new FakeCommandRunner().On("check one", Failure, FakeCommand.Pass());
        await h.Open();
        await h.Scheduler.RetryAsync(run.Id, null);
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Single(h.Commands.Requests);
        var attempts = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(3, attempts.Count);
        Assert.Equal(FinalVerificationOutcome.Cancelled, Assert.Single(attempts[1].Outcomes).Outcome);
        Assert.Single(attempts, a => a.RetryOf is not null);
        Assert.Single(h.Workspaces.Inner.CommitMessages);
    }
}
