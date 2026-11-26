using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

/// <summary>Send back, accept and stop on a ReviewFailed run, and the fix task and next round they lead to.</summary>
public partial class RunSchedulerTests
{
    /// <summary>A repository run in ReviewFailed after round 1: Task 1 Done, one failed code-quality review with Must findings.</summary>
    private static async Task<(Run Run, long ReviewId)> SeedReviewFailedAsync(Harness h, int findings = 1, string repo = "r")
    {
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), repo, h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)], [], []));
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Only task", "Do it.", ["AC1"], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, FirstSha, ["a.cs"]);
        var reviewId = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "bad", [],
            [.. Enumerable.Range(0, findings).Select(i => new ReviewFinding(RuleSeverity.Must, null, "a.cs", 10 + i, $"Problem {i}", "Fix it"))],
            Task: null)
        {
            Reviewer = "code-quality",
            Round = 1,
            Model = "sonnet",
            Status = ReviewStatus.Fail,
        });
        var failed = await h.Store.SetRunStateAsync(run.Id, RunState.ReviewFailed, "review panel round 1: code-quality failed");
        return (failed, reviewId);
    }

    private static async Task<long> ReviewIdOfAsync(Harness h, long runId, string reviewer, int round = 1) =>
        (await h.Store.ListReviewsAsync(runId)).Last(r => r.Reviewer == reviewer && r.Round == round).Id;

    [Fact]
    public async Task Send_back_adds_one_pending_fix_task_and_queues_the_run()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, id) = await SeedReviewFailedAsync(h, findings: 2);

        var queued = await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, "please");

        Assert.Equal(RunState.Queued, queued!.State);
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(run.Id))!.State);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        var fix = Assert.Single(tasks, t => t.State == TaskState.Pending);
        Assert.Equal(2, tasks.Count);
        Assert.Equal("Fix review findings (round 1)", fix.Title);
        Assert.Equal(1, fix.FixRound);
        Assert.Contains("Problem 0", fix.Description);
        Assert.DoesNotContain("Problem 1", fix.Description);
        Assert.Contains("please", fix.Description);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Equal(1, decision.Round);
        Assert.Equal([$"{id}:0"], decision.Selected);
        Assert.Equal([$"{id}:1"], decision.Dismissed);
        Assert.Equal("please", decision.Note);
    }

    [Fact]
    public async Task Send_back_of_a_missing_run_gives_null()
    {
        await using var h = new Harness(startLoop: false);
        Assert.Null(await h.Scheduler.FixAsync(99, [], true, null));
        Assert.Null(await h.Scheduler.AcceptAsync(99, null));
    }

    [Fact]
    public async Task Fix_round_runs_only_the_fix_task_then_round_2_with_failed_reviewers_and_acceptance()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("acceptance", null), ("code-quality", null)));
        var cqCalls = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            if (IsPanelReviewer(call.Request, "code-quality"))
                return Task.FromResult(Interlocked.Increment(ref cqCalls) == 1 ? PanelMust : PanelPass);
            return Task.FromResult(Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");

        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Equal(2, executions.Count(e => e.Stage == "implement"));
        Assert.Single(executions, e => e.Stage == "review:code-quality#2");
        Assert.Single(executions, e => e.Stage == "review:acceptance#2");
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Done], tasks.Select(t => t.State));
        Assert.Equal(1, tasks[1].FixRound);
        Assert.Equal(2, h.Workspaces.CommitMessages.Count);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    [Fact]
    public async Task Overruled_reviewer_is_not_rerun_and_run_succeeds()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("code-quality", null), ("ui", null)));
        var cqCalls = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsPanelReviewer(call.Request, "ui")) return Task.FromResult(PanelMust);
            if (IsPanelReviewer(call.Request, "code-quality"))
                return Task.FromResult(Interlocked.Increment(ref cqCalls) == 1 ? PanelMust : PanelPass);
            return Task.FromResult(Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        Assert.Equal("review panel round 1: code-quality, ui failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");
        var uiId = await ReviewIdOfAsync(h, run.Id, "ui");

        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "review:code-quality#2");
        Assert.DoesNotContain(executions, e => e.Stage == "review:ui#2");
        Assert.Equal([$"{uiId}:0"], Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id)).Dismissed);
    }

    [Fact]
    public async Task Error_only_send_back_adds_no_fix_task_and_reruns_that_reviewer()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("code-quality", null)));
        var cqCalls = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsPanelReviewer(call.Request, "code-quality"))
                return Task.FromResult(Interlocked.Increment(ref cqCalls) <= 2 ? Unreadable : PanelPass);
            return Task.FromResult(Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");

        await h.Scheduler.FixAsync(run.Id, [$"{id}:error"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(1, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "implement"));
        Assert.Contains(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "review:code-quality#2");
        Assert.Equal(ReviewStatus.Pass, (await h.Store.ListReviewsAsync(run.Id)).Last(r => r.Round == 2).Status);
    }

    [Fact]
    public async Task Fix_task_without_changes_stores_explanation_and_goes_to_panel()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("code-quality", null)));
        // Round 1: no-changes check, review check, commit and panel ask; the fix task then finds nothing changed.
        h.Workspaces.ChangedFiles = [["a.cs"], ["a.cs"], ["a.cs"], ["a.cs"], []];
        var cqCalls = 0;
        Answer(h, Investigation("Only task"), async (call, _, _) =>
        {
            if (call.Request.Role == "implement" && call.Request.Prompt.Contains("review round 1", StringComparison.Ordinal))
            {
                await call.OnOutput(new AgentOutput("text", "The finding is wrong."));
                return Ok;
            }
            if (call.Request.Role != "review") return Ok;
            if (IsPanelReviewer(call.Request, "code-quality"))
                return Interlocked.Increment(ref cqCalls) == 1 ? PanelMust : PanelPass;
            return Approve;
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");

        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var fix = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Done, fix.State);
        Assert.Contains("The finding is wrong.", fix.Explanation);
        Assert.Single(h.Workspaces.CommitMessages);
        Assert.Contains(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "review:code-quality#2");
    }

    [Fact]
    public async Task Fix_task_rejected_for_good_fails_run_without_replan()
    {
        await using var h = new Harness(maxAttempts: 1, maxReplans: 2, review: true, reviewers: Panel(("code-quality", null)));
        var fixing = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsPanelReviewer(call.Request, "code-quality")) return Task.FromResult(PanelMust);
            // The per-task review of the fix task rejects its attempt.
            return Task.FromResult(Volatile.Read(ref fixing) == 1 ? Reject : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");

        Volatile.Write(ref fixing, 1);
        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "replan");
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal(TaskState.Failed, (await h.Store.ListTasksAsync(run.Id))[1].State);
    }

    [Fact]
    public async Task Send_back_refused_at_max_rounds()
    {
        await using var h = new Harness(startLoop: false, review: true, maxReviewRounds: 1, reviewers: Panel(("code-quality", null)));
        var (run, _) = await SeedReviewFailedAsync(h);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));

        Assert.Equal("Round 1 is the last review round (maxReviewRounds 1). Accept or stop the run.", ex.Message);
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(RunState.ReviewFailed, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Send_back_refused_for_empty_selection()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, _) = await SeedReviewFailedAsync(h);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], false, null));

        Assert.Equal("Select at least one item to send back, or accept the run.", ex.Message);
    }

    [Fact]
    public async Task Send_back_refused_when_the_run_is_not_ReviewFailed()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", h.RepoPath);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));

        Assert.Equal($"Run #{run.Id} is Queued. Only a run whose review failed can be sent back.", ex.Message);
    }

    [Fact]
    public async Task Send_back_refused_for_foreign_or_malformed_ref_and_stores_nothing()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, id) = await SeedReviewFailedAsync(h);
        var (_, foreignId) = await SeedReviewFailedAsync(h);

        foreach (var reference in new[] { "abc", $"{foreignId}:0", $"{id}:5", $"{id}:criterion:AC1", $"{id}:error" })
        {
            var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [$"{id}:0", reference], false, null));
            Assert.Equal($"Reference '{reference}' is not a blocking item of round 1.", ex.Message);
        }

        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(RunState.ReviewFailed, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Send_back_refused_when_repo_no_longer_configured()
    {
        await using var h = new Harness(startLoop: false, review: true);
        var (run, _) = await SeedReviewFailedAsync(h, repo: "gone");

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));

        Assert.Equal("Repository 'gone' is no longer configured.", ex.Message);
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
    }

    [Fact]
    public async Task Send_back_waits_while_another_run_is_Paused()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(startLoop: false, time: time, review: true, reviewers: Panel(("code-quality", null)));
        var (run, id) = await SeedReviewFailedAsync(h);
        var other = await h.Store.AddRunAsync("pbi:43", "other", PbiSnapshot.Create("body"));
        await h.Store.SetRunStateAsync(other.Id, RunState.Running);
        await h.Store.PauseRunAsync(other.Id, LimitNow.AddDays(1));
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));

        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await Task.Delay(300);

        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(other.Id))!.State);
    }

    [Fact]
    public async Task Accept_records_open_items_and_note_and_succeeds()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, id) = await SeedReviewFailedAsync(h, findings: 2);

        var accepted = await h.Scheduler.AcceptAsync(run.Id, "good enough");

        Assert.Equal(RunState.Succeeded, accepted!.State);
        Assert.NotNull((await h.Store.GetRunAsync(run.Id))!.FinishedAt);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.Accept, decision.Action);
        Assert.Equal(1, decision.Round);
        Assert.Empty(decision.Selected);
        Assert.Equal([$"{id}:0", $"{id}:1"], decision.Dismissed);
        Assert.Equal("good enough", decision.Note);
        Assert.Single(await h.Store.ListTasksAsync(run.Id));

        var again = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.AcceptAsync(run.Id, null));
        Assert.Equal($"Run #{run.Id} is Succeeded. Only a run whose review failed can be accepted.", again.Message);
    }

    [Fact]
    public async Task Stop_on_ReviewFailed_stops()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, _) = await SeedReviewFailedAsync(h);

        Assert.True(await h.Scheduler.StopAsync(run.Id));

        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.False(await h.Scheduler.StopAsync(run.Id));
    }

    [Fact]
    public async Task ReviewFailed_survives_restart_and_can_be_sent_back()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)));
        var (run, id) = await SeedReviewFailedAsync(h);
        Answer(h, Investigation("Only task"), (call, _, _) =>
            Task.FromResult(call.Request.Role == "review" && IsPanelReviewer(call.Request, "code-quality") ? PanelPass
                : call.Request.Role == "review" ? Approve : Ok));

        // The loop starts as after a factory restart: it fails the interrupted runs first. A second run only
        // finishes once that pass is over.
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        var second = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(second.Id, RunState.Succeeded);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.ReviewFailed, stored.State);
        Assert.Null(stored.FinishedAt);

        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Contains(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "review:code-quality#2");
    }
}
