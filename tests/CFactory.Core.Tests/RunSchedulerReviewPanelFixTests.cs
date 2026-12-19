using System.Text.Json;
using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

/// <summary>Send back, accept and stop on a ReviewFailed run, and the fix task and next round they lead to.</summary>
public partial class RunSchedulerTests
{
    /// <summary>A repository run in ReviewFailed after round 1: Task 1 Done, one failed code-quality review with Must findings.</summary>
    private static async Task<(Run Run, long ReviewId)> SeedReviewFailedAsync(Harness h, int findings = 1, string repo = "r", bool testCriterion = false)
    {
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), repo, h.RepoPath, agentBackend: h.Config.AgentBackend);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, testCriterion ? CriterionCheck.Test : CriterionCheck.Review, null)], [], []));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_checklist_contains_only_selected_replay_cases(bool all)
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("code-quality", null)), pi: new() { DefaultModel = "gpt" });
        var (run, _) = await SeedReviewFailedAsync(h, testCriterion: true);
        var cases = new[]
        {
            "Case: unique rejection then approval without citation\nExpected: link rejection\nProof: Older_feedback_prefers_the_only_rejection_over_a_later_approval",
            "Case: two rejections without citation\nExpected: retain details without link, never pick latest\nProof: Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details",
            "Case: two rejections with valid citation\nExpected: link cited rejection\nProof: Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details",
            "Case: missing structured citation with another rejection\nExpected: retain details without link or fallback\nProof: Missing_cited_execution_preserves_details",
            "Case: approval only, matching pair or cited approval\nExpected: retain details without link in both cases\nProof: Approval_for_same_pair_does_not_replace_rejection_details",
            "Case: checklist-like legacy prose with one rejection\nExpected: link rejection\nProof: Legacy_prose_starting_with_checklist_token_links_to_only_rejection"
        };
        var id = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "bad", [],
            [.. cases.Select((c, i) => new ReviewFinding(RuleSeverity.Must, null, "a.cs", i + 1, $"Replay {i}", "Decision rule: Resolve rejection feedback\n" + c))], Task: null)
        { Reviewer = "code-quality", Round = 1, Status = ReviewStatus.Fail });

        await h.Scheduler.FixAsync(run.Id, all ? [] : [$"{id}:0"], all, "operator note");

        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(all ? cases.Length : 1, decision.Selected.Count);
        Assert.Equal(all ? 0 : cases.Length - 1, decision.Dismissed.Count);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(2, tasks.Count);
        var fix = Assert.Single(tasks, t => t.State == TaskState.Pending);
        Assert.Equal(1, fix.FixRound);
        Assert.Contains("AC1", fix.Criteria);
        Assert.Contains("Developer's note: operator note", fix.Description);
        Assert.Contains("### Decision rule: Resolve rejection feedback", fix.Description);
        for (var i = 0; i < cases.Length; i++)
        {
            var reference = $"{id}:{i}";
            if (all || i == 0)
            {
                Assert.Contains(reference, decision.Selected);
                Assert.Contains(reference, fix.Description);
                Assert.Contains(cases[i], fix.Description);
            }
            else
            {
                Assert.Contains(reference, decision.Dismissed);
                Assert.DoesNotContain(reference, fix.Description);
                Assert.DoesNotContain(cases[i], fix.Description);
            }
        }
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(run.Id))!.State);

        string? prompt = null;
        var panelPrompts = new System.Collections.Concurrent.ConcurrentBag<string>();
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement") prompt = call.Request.Prompt;
            if (call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                panelPrompts.Add(call.Request.Prompt);
            return Task.FromResult(call.Request.Role != "review" ? Ok with { FinalText = PanelReply.Success(call.Request) } : IsFinalReview(call.Request) ? FinalApprove : Approve);
        });
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var panelPrompt = Assert.Single(panelPrompts);
        var materialStart = panelPrompt.IndexOf("<repair_material>", StringComparison.Ordinal) + "<repair_material>".Length;
        var materialEnd = panelPrompt.IndexOf("</repair_material>", StringComparison.Ordinal);
        using var material = JsonDocument.Parse(panelPrompt[materialStart..materialEnd]);
        var carriedDescription = Assert.Single(material.RootElement.EnumerateArray()).GetProperty("description").GetString();
        Assert.Equal(fix.Description, carriedDescription);
        for (var i = 0; i < cases.Length; i++)
        {
            if (all || i == 0) Assert.Contains(cases[i], carriedDescription);
            else Assert.DoesNotContain(cases[i], carriedDescription);
        }
        Assert.NotNull(prompt);
        using var task = JsonDocument.Parse(TaskBlockOf(prompt)["<task>".Length..]);
        var description = task.RootElement.GetProperty("description").GetString()!;
        Assert.Contains("Developer's note: operator note", prompt);
        Assert.Contains("AC1", prompt);
        Assert.Contains("### Decision rule: Resolve rejection feedback", prompt);
        Assert.DoesNotContain("<required_tests>", prompt);
        for (var i = 0; i < cases.Length; i++)
        {
            if (all || i == 0)
            {
                Assert.Contains($"{id}:{i}", prompt);
                Assert.Contains(cases[i], description);
            }
            else
            {
                Assert.DoesNotContain($"{id}:{i}", prompt);
                Assert.DoesNotContain(cases[i], description);
            }
        }
    }

    [Fact]
    public async Task Selected_legacy_unmet_criterion_reaches_fix_task_and_implementer()
    {
        await using var h = new Harness(startLoop: false, review: true, reviewers: Panel(("acceptance", null)));
        var (run, _) = await SeedReviewFailedAsync(h);
        const string reason = "Legacy reason: logout still fails on expired sessions.";
        var id = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "bad", [], [], Task: null, Criteria: [new CriterionResult("AC1", false, reason)])
        { Reviewer = "acceptance", Round = 1, Status = ReviewStatus.Fail });
        var reference = $"{id}:criterion:AC1";
        await h.Scheduler.FixAsync(run.Id, [reference], false, "check expiry");
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal([reference], decision.Selected);
        var fix = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.State == TaskState.Pending);
        Assert.Equal(1, fix.FixRound);
        Assert.Contains(reference, fix.Description);
        Assert.Contains(reason, fix.Description);
        Assert.DoesNotContain("Proof:", fix.Description);
        string? prompt = null;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement") prompt = call.Request.Prompt;
            return Task.FromResult(call.Request.Role != "review" ? Ok with { FinalText = PanelReply.Success(call.Request) } : IsFinalReview(call.Request) ? FinalApprove : Approve);
        });
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.NotNull(prompt);
        Assert.Contains(reference, prompt);
        Assert.Contains(reason, prompt);
        Assert.Contains("AC1", prompt);
        Assert.Contains("check expiry", prompt);
        Assert.DoesNotContain("Proof:", prompt);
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
        using var rules = new TempRules(("general.md", GeneralRule));
        await using var h = new Harness(review: true, rulesFolder: rules.Folder,
            reviewers: Panel(("acceptance", null), ("code-quality", null)));
        var cqCalls = 0;
        string? fixPrompt = null;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement" && call.Request.Prompt.Contains("review round 1", StringComparison.Ordinal))
                fixPrompt = call.Request.Prompt;
            if (call.Request.Role != "review") return Task.FromResult(Ok with { FinalText = PanelReply.Success(call.Request) });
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
        var taskRequests = h.Runner.Requests.Where(r => r.Role == "review"
            && !r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, taskRequests.Length);
        AssertObservableProofGuidance(taskRequests[0].Prompt);
        AssertObservableProofGuidance(taskRequests[1].Prompt);
        var fixReview = Assert.Single(executions, e => e.Stage == "review" && e.Task == tasks[1].Number);
        Assert.Equal(1, fixReview.Attempt);
        await AssertReviewReceiptAsync(h, fixReview, taskRequests[1], ["general"]);
        Assert.True(Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.ExecutionId == fixReview.Id).Approved);
        foreach (var reviewer in new[] { "acceptance", "code-quality" })
        {
            var requests = h.Runner.Requests.Where(r => IsPanelReviewer(r, reviewer)).ToArray();
            Assert.Equal(2, requests.Length);
            if (reviewer == "acceptance")
            {
                AssertObservableProofGuidance(requests[0].Prompt);
                AssertObservableProofGuidance(requests[1].Prompt);
            }
            else
            {
                AssertObservableProofGuidance(requests[0].Prompt, occurrences: 0);
                AssertObservableProofGuidance(requests[1].Prompt, occurrences: 0);
            }
            var row = Assert.Single(executions, e => e.Stage == $"review:{reviewer}#2");
            await AssertReviewReceiptAsync(h, row, requests[1], ["general"], reviewer, round: 2);
        }
        Assert.NotNull(fixPrompt);
        Assert.Contains("Repair checklist", fixPrompt);
        Assert.Contains($"{id}:0", fixPrompt);
        Assert.Contains("Individual blocker", fixPrompt);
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
            if (call.Request.Role != "review") return Task.FromResult(Ok with { FinalText = PanelReply.Success(call.Request) });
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
                return Ok with { FinalText = PanelReply.Success(call.Request, dispute: true) };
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
            if (call.Request.Role != "review") return Task.FromResult(Ok with { FinalText = PanelReply.Success(call.Request) });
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
    public async Task Accept_opens_at_the_saved_base_and_still_requires_a_current_verification_pass()
    {
        await using var h = new TaskRecoveryHarness();
        await h.Store.InitializeAsync();
        h.UseWorkspaces(h.Workspaces);
        var repo = h.Config.Repos["r"];
        var run = await h.Store.AddEnrolledRunAsync("text", "title", PbiSnapshot.Create("PBI"), "r", repo.Path, repo.Verify);
        const string savedBase = "fedcba9876543210fedcba9876543210fedcba98";
        h.Workspaces.Head = savedBase;
        var workspace = await h.Workspaces.CreateAsync(repo.Path, savedBase, Path.Combine(h.Root, "retained"),
            $"cfactory/run-{run.Id}", CancellationToken.None);
        await h.Store.SetRunWorkspaceAsync(run.Id, workspace.Branch, workspace.Path, savedBase);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        File.WriteAllText(Path.Combine(workspace.Path, "changed.txt"), "implementation");
        var candidate = await h.Workspaces.CommitAllAsync(workspace, "implementation", CancellationToken.None);
        await h.Store.SetRunCommitAsync(run.Id, candidate, ["changed.txt"]);
        await h.Store.SetRunStateAsync(run.Id, RunState.ReviewFailed);

        var refused = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.AcceptAsync(run.Id, null));
        Assert.Contains("no completed independent final-verification pass", refused.Message);
        Assert.Equal(RunState.ReviewFailed, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));

        var execution = await h.Store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
        var invocation = await h.Store.StartFinalVerificationAsync(run.Id, candidate, execution.Id);
        await h.Store.AddFinalVerificationOutcomeAsync(invocation,
            new(0, Assert.Single(repo.Verify).Name, FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
        await h.Store.CompleteFinalVerificationAsync(invocation);
        await h.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);

        Assert.Equal(RunState.Succeeded, (await h.Scheduler.AcceptAsync(run.Id, null))!.State);
        Assert.Equal([savedBase, savedBase], h.Workspaces.OpenedBases);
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
                : call.Request.Role == "review" ? Approve : Ok with { FinalText = PanelReply.Success(call.Request) }));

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
