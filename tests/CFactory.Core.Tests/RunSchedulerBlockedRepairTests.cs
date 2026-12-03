using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Declared_blockage_stops_before_verification_without_retry_replan_reset_or_commit(bool pi, bool unchanged)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxReplans: 2, pi: pi ? new PiConfig { DefaultModel = "model" } : null);
        h.Workspaces.Snapshots = unchanged ? ["A", "A"] : ["A", "B"];
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            Assert.Equal(2, index); // No identical blocked attempt or replanner is allowed.
            var id = $"R{(await Reviews(h.Store, 1))[0].Id}-B1";
            Assert.Contains("'not implemented', 'tests missing'", call.Request.Prompt);
            Assert.Contains("Continue implementing that work", call.Request.Prompt);
            return Ok with { FinalText = Claim(id, "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(["implement", "review", "implement"], h.Runner.Requests.Select(r => r.Role));
        Assert.Equal(2, (await Implements(h.Store, run.Id)).Count);
        Assert.Single(await Reviews(h.Store, run.Id));
        // Only the first implementation was verified. The blocked response gets no full checks.
        Assert.Equal(2, h.Commands.Requests.Count);
        var gate = Assert.Single(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason).Feedback;
        Assert.Equal(2, gate.Attempt);
        Assert.Contains("Required schema decision unavailable", gate.Details);
        var failed = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Contains("Operator question:", failed.FailureReason);
        Assert.Contains("reported impediment", failed.FailureReason);
        Assert.Null(failed.CommitSha);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.DoesNotContain("remove", h.Workspaces.Calls);
        Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id)).State);
    }

    [Fact]
    public async Task Operator_stop_preserves_completed_tasks_and_the_existing_rejected_review()
    {
        await using var h = new Harness(startLoop: false, review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxReplans: 2);
        var run = await h.SubmitRepoRunAsync();
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Accepted", "Already delivered", [], []), new TaskDraft("Repair", "Remaining work", [], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, FirstSha, ["accepted.cs"]);
        var done = (await h.Store.ListTasksAsync(run.Id))[0];
        var finding = new ReviewFinding(RuleSeverity.Must, null, "repair.cs", 1, "Unresolved", "Supply evidence");
        var source = new Review(1, 9001, false, "reject", [], [finding], Task: 2);
        await h.Store.AddReviewAsync(run.Id, source);
        var savedReview = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        await h.Store.AddFeedbackAsync(run.Id, "implement", ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 9001), 2);
        h.Runner.Script(Ok with { FinalText = Claim("R9001-B1", "blocked") });
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(done, (await h.Store.ListTasksAsync(run.Id))[0]);
        Assert.Equal(savedReview, Assert.Single(await h.Store.ListReviewsAsync(run.Id)));
        Assert.Equal("implement", Assert.Single(h.Runner.Requests).Role);
        Assert.Empty(h.Commands.Requests);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        var gate = Assert.Single(await h.Store.ListStoredFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        Assert.Equal(2, gate.Task);
    }

    [Fact]
    public async Task A_blockage_in_the_inner_repair_skips_subsequent_checks_and_preserves_prior_failure_feedback()
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxVerifyRepairs: 3, maxReplans: 2);
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "compiler failure"));
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 2) return CompleteRepairClaims(call.Request, Ok);
            Assert.Equal(3, index);
            var id = $"R{(await Reviews(h.Store, 1))[0].Id}-B1";
            return Ok with { FinalText = Claim(id, "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(4, h.Runner.Requests.Count);
        Assert.Equal(3, h.Commands.Requests.Count); // First build/test; second build failed. No rerun after blockage.
        var feedback = await h.Store.ListFeedbackAsync(run.Id);
        Assert.Single(feedback, f => f.Feedback.Source == "build");
        Assert.Single(feedback, f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        Assert.Single(await Reviews(h.Store, run.Id));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("stale")]
    [InlineData("commentary")]
    public async Task Untrusted_blocked_prose_or_incomplete_contract_does_not_skip_normal_checks(string kind)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 2);
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            var id = $"R{(await Reviews(h.Store, 1))[0].Id}-B1";
            if (index == 2)
            {
                await call.OnOutput(new AgentOutput("text", Claim(id, "blocked")));
                return kind switch
                {
                    "malformed" => Ok with { FinalText = "{\"dispositions\":[{\"status\":\"blocked\"}]}" },
                    "stale" => Ok with { FinalText = Claim("R9999-B1", "blocked") },
                    _ => CompleteRepairClaims(call.Request, Ok)
                };
            }
            return Approve;
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, kind == "commentary" ? RunState.Succeeded : RunState.Failed);
        Assert.Equal(4, h.Commands.Requests.Count); // Both attempts still get full verification.
        var feedback = await h.Store.ListFeedbackAsync(run.Id);
        Assert.DoesNotContain(feedback, f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        if (kind != "commentary") Assert.Single(feedback, f => f.Feedback.Reason == ReviewCheck.HandoffReason);
        Assert.Equal(kind == "commentary" ? 2 : 1, (await Reviews(h.Store, run.Id)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_reviews_and_fix_rounds_do_not_acquire_blocked_preflight(bool fixRound)
    {
        await using var h = new Harness(startLoop: false, review: true, investigate: false, verify: BuildAndTest);
        var run = await h.SubmitRepoRunAsync();
        if (fixRound)
        {
            await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Fix", "Fix panel findings", [], [], FixRound: 1)]);
            var finding = new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "old problem", "fix");
            await h.Store.AddReviewAsync(run.Id, new Review(1, 9001, false, "old rejection", [], [finding], Task: 1));
            await h.Store.AddFeedbackAsync(run.Id, "implement", ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 9001), 1);
        }
        h.Runner.Script(Ok with { FinalText = Claim("R9001-B1", "blocked") }, Approve);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Equal(["implement", "review"], h.Runner.Requests.Select(r => r.Role));
        Assert.DoesNotContain("<task_review_checklist>", h.Runner.Requests[0].Prompt);
        Assert.DoesNotContain(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
    }

    [Fact]
    public async Task Blocked_preflight_cannot_mask_a_tampered_workspace()
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 3);
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            h.Workspaces.Throws["verify"] = new WorkspaceException("workspace tampered during implementation");
            return Ok with { FinalText = Claim($"R{(await Reviews(h.Store, 1))[0].Id}-B1", "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Contains("workspace tampered", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.DoesNotContain(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Single(await Reviews(h.Store, run.Id));
    }
}
