using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

/// <summary>The review panel: reviewers in parallel, ReviewFailed, usage limits mid round.</summary>
public partial class RunSchedulerTests
{
    private static readonly AgentResult PanelPass = new(true, null, 4, 2, """{"summary":"fine","findings":[]}""");

    private static readonly AgentResult PanelMust = new(true, null, 4, 2,
        """{"summary":"bad","findings":[{"severity":"must","problem":"P"}]}""");

    private static List<ReviewerConfig> Panel(params (string Name, string? Model)[] reviewers) =>
        [.. reviewers.Select(r => new ReviewerConfig { Name = r.Name, Model = r.Model })];

    private static bool IsPanelReviewer(AgentRequest request, string name) =>
        request.Role == "review" && request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
        && request.Prompt.Contains($"You are the {name} reviewer", StringComparison.Ordinal);

    [Fact]
    public async Task Two_reviewers_run_in_parallel_with_their_own_models()
    {
        using var rules = new TempRules(("general.md", GeneralRule));
        await using var h = new Harness(review: true, reviewModel: "sonnet", rulesFolder: rules.Folder,
            reviewers: Panel(("acceptance", null), ("code-quality", "opus")));
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Answer(h, Investigation("Only task"), async (call, _, _) =>
        {
            if (call.Request.Role != "review") return Ok;
            if (!call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)) return Approve;
            if (Interlocked.Increment(ref arrived) == 2) both.SetResult();
            // Each reviewer waits for the other: only a parallel run gets past this.
            await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return IsFinalReview(call.Request) ? FinalApprove : PanelPass;
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        foreach (var (reviewer, model) in new[] { ("acceptance", "sonnet"), ("code-quality", "opus") })
        {
            var row = Assert.Single(executions, e => e.Stage == $"review:{reviewer}#1");
            Assert.Null(row.Task);
            Assert.Equal(1, row.Attempt);
            Assert.Equal(model, row.Model);
            var request = Assert.Single(h.Runner.Requests, r => IsPanelReviewer(r, reviewer));
            await AssertReviewReceiptAsync(h, row, request, ["general"], reviewer, round: 1);
        }
        Assert.Equal(["acceptance", "code-quality"],
            (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Reviewer is not null).Select(r => r.Reviewer!).Order());
    }

    [Fact]
    public async Task Only_non_acceptance_reviewers_are_told_to_leave_test_execution_evidence_to_acceptance()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("acceptance", null), ("edge-cases", null)));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (!call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)) return Task.FromResult(Approve);
            return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove : PanelPass);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var edgeCases = Assert.Single(h.Runner.Requests, r => IsPanelReviewer(r, "edge-cases")).Prompt;
        Assert.Contains(FinalReviewPrompt.TestEvidenceScope, edgeCases);
        Assert.DoesNotContain(FinalReviewPrompt.TestEvidenceScope,
            Assert.Single(h.Runner.Requests, r => IsPanelReviewer(r, "acceptance")).Prompt);
        Assert.Contains("missing test execution evidence", FinalReviewPrompt.TestEvidenceScope);
        Assert.Contains("acceptance reviewer", FinalReviewPrompt.TestEvidenceScope);
    }

    [Theory]
    [InlineData("should", ReviewStatus.Pass, RunState.Succeeded)]
    [InlineData("must", ReviewStatus.Fail, RunState.ReviewFailed)]
    public async Task Security_reviewer_uses_read_only_panel_and_verdict_rules(
        string severity, ReviewStatus status, RunState state)
    {
        await using var h = new Harness(review: true, reviewers: Panel(("security", "security-model")));
        var verdict = new AgentResult(true, null, 4, 2,
            "{\"summary\":\"security review\",\"findings\":[{\"severity\":\"" + severity + "\",\"problem\":\"P\"}]}");
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            return Task.FromResult(IsPanelReviewer(call.Request, "security") ? verdict : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, state);

        var request = Assert.Single(h.Runner.Requests, r => IsPanelReviewer(r, "security"));
        Assert.DoesNotContain("Judge, for every criterion", request.Prompt);
        Assert.DoesNotContain("For every criterion give an evidence list", request.Prompt);
        Assert.DoesNotContain("criteria holds exactly one entry", request.Prompt);
        Assert.DoesNotContain("\"approved\": false", request.Prompt);
        Assert.DoesNotContain("\"evidence\": [", request.Prompt);
        Assert.Contains("Use the PBI and specification as context for your assigned focus. Report findings only within that focus; " +
            "apply the following shared severity rules only to findings within your assigned focus.", request.Prompt);
        Assert.Contains(ReviewPrompt.MustCases, request.Prompt);
        Assert.Contains("<specification>", request.Prompt);
        Assert.Contains("<diff>", request.Prompt);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal("security-model", request.Model);
        Assert.Contains(ReviewerFocus.Load(new ReviewerConfig { Name = "security" }, "unused"), request.Prompt);
        Assert.EndsWith(
            "Finish with your verdict: one JSON object in this form: " +
            "{\"summary\": \"...\", \"findings\": [{\"severity\": \"must\", \"rule\": null, \"file\": \"src/A.cs\", " +
            "\"line\": 1, \"problem\": \"...\", \"fix\": \"...\"}]}. severity is \"must\" for a problem that has to be " +
            "fixed, \"should\" for advice. rule is the id of the rule the finding breaks, or null. line may be null. " +
            "End your answer with that JSON object and write nothing after it.", request.Prompt);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "review:security#1");
        Assert.Null(execution.Task);
        Assert.Equal("security-model", execution.Model);
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer is not null);
        Assert.Equal("security", review.Reviewer);
        Assert.Equal("security-model", review.Model);
        Assert.Equal(1, review.Round);
        Assert.Equal(execution.Id, review.ExecutionId);
        Assert.Equal(status, review.Status);
        Assert.Empty(review.Criteria);
        Assert.Single(review.Findings);
        var storedRun = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(state, storedRun.State);
        if (state == RunState.ReviewFailed)
            Assert.Equal("review panel round 1: security failed", storedRun.FailureReason);
    }

    [Fact]
    public async Task One_failing_reviewer_ends_run_ReviewFailed_and_keeps_worktree()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("acceptance", null), ("code-quality", "opus")));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            return Task.FromResult(IsPanelReviewer(call.Request, "code-quality") ? PanelMust : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("review panel round 1: code-quality failed", stored.FailureReason);
        Assert.NotNull(stored.WorktreePath);
        Assert.Empty(h.Workspaces.Removed);
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Reviewer is not null).ToList();
        Assert.Equal(ReviewStatus.Pass, reviews.Single(r => r.Reviewer == "acceptance").Status);
        Assert.Equal(ReviewStatus.Fail, reviews.Single(r => r.Reviewer == "code-quality").Status);
    }

    [Fact]
    public async Task Unreadable_twice_gives_error_row_and_ReviewFailed()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("code-quality", null)));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            return Task.FromResult(IsPanelReviewer(call.Request, "code-quality") ? Unreadable : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        Assert.Equal("review panel round 1: code-quality failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "review:code-quality#1").ToList();
        Assert.Equal(2, executions.Count);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer is not null);
        Assert.Equal(ReviewStatus.Error, error.Status);
        Assert.Equal(1, error.Round);
        Assert.Equal(executions[^1].Id, error.ExecutionId);
        Assert.Empty(error.Findings);
    }

    [Fact]
    public async Task Acceptance_is_skipped_without_criteria_and_counts_as_pass()
    {
        await using var h = new Harness(review: true, investigate: false,
            reviewers: Panel(("acceptance", null), ("code-quality", null)));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            return Task.FromResult(IsPanelReviewer(call.Request, "code-quality") ? PanelPass : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.DoesNotContain(executions, e => e.Stage.StartsWith("review:acceptance", StringComparison.Ordinal));
        Assert.Single(executions, e => e.Stage == "review:code-quality#1");
    }

    [Fact]
    public async Task Empty_repo_reviewer_list_succeeds_without_panel_executions()
    {
        await using var h = new Harness(review: true, reviewers: []);
        Answer(h, Investigation("Only task"), (call, _, _) =>
            Task.FromResult(call.Request.Role == "review" ? Approve : Ok));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage.StartsWith("review:", StringComparison.Ordinal));
        Assert.DoesNotContain(h.Runner.Requests, r => r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Usage_limit_mid_round_lets_running_reviewers_finish_and_resume_runs_only_missing_ones()
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(maxAttempts: 1, review: true, time: time,
            reviewers: Panel(("acceptance", null), ("code-quality", null)));
        var limitReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptanceCalls = 0;
        Answer(h, Investigation("Only task"), async (call, _, _) =>
        {
            if (call.Request.Role != "review") return Ok;
            if (IsFinalReview(call.Request))
            {
                if (Interlocked.Increment(ref acceptanceCalls) > 1) return FinalApprove;
                limitReturned.SetResult();
                return Limited();
            }
            if (IsPanelReviewer(call.Request, "code-quality"))
            {
                // Still running when the other reviewer hits the limit.
                await limitReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
                return PanelPass;
            }
            return Approve;
        });

        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);

        var stored = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer is not null);
        Assert.Equal("code-quality", stored.Reviewer);
        Assert.Equal(1, stored.Round);

        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "review:code-quality#1");
        Assert.Equal([ExecutionState.Limited, ExecutionState.Succeeded],
            executions.Where(e => e.Stage == "review:acceptance#1").Select(e => e.State));
        Assert.DoesNotContain(executions, e => e.Stage.EndsWith("#2", StringComparison.Ordinal));
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Reviewer is not null && r.Round == 1));
    }

    [Fact]
    public async Task ReviewFailed_run_does_not_block_a_queued_run()
    {
        await using var h = new Harness(maxActiveRuns: 1, review: true);
        AnswerFinal(h, Investigation("Only task"), FinalUnmet);

        var first = await h.SubmitRepoRunAsync();
        var second = await h.SubmitRepoRunAsync();

        await h.Notifier.WaitForRunStateAsync(first.Id, RunState.ReviewFailed);
        await h.Notifier.WaitForRunStateAsync(second.Id, RunState.ReviewFailed);
        Assert.Null((await h.Store.GetRunAsync(first.Id))!.FinishedAt);
    }

    private static Review Rev(long id, string reviewer, int round) =>
        new(1, id, false, "s", [], [], Task: null) { Id = id, Reviewer = reviewer, Round = round, Status = ReviewStatus.Fail };

    private static readonly IReadOnlyList<ReviewerConfig> Configured =
        Panel(("acceptance", null), ("code-quality", null), ("ui", null));

    [Fact]
    public void Round_one_selects_every_configured_reviewer()
    {
        Assert.Equal(["acceptance", "code-quality", "ui"],
            ReviewPanelStep.Selected(1, Configured, null, [], true));
    }

    [Fact]
    public void An_overruled_reviewer_is_not_rerun()
    {
        var reviews = new[] { Rev(1, "ui", 1), Rev(2, "code-quality", 1) };
        var previous = new ReviewDecision(1, ReviewAction.SendBack, ["2:0"], ["1:0"], null);

        Assert.Equal(["acceptance", "code-quality"], ReviewPanelStep.Selected(2, Configured, previous, reviews, true));
    }

    [Fact]
    public void Acceptance_is_rerun_after_a_fix_but_not_for_an_error_only_selection()
    {
        var reviews = new[] { Rev(2, "code-quality", 1) };

        var fixed_ = new ReviewDecision(1, ReviewAction.SendBack, ["2:0"], [], null);
        Assert.Contains("acceptance", ReviewPanelStep.Selected(2, Configured, fixed_, reviews, true));

        var errorOnly = new ReviewDecision(1, ReviewAction.SendBack, ["2:error"], [], null);
        Assert.Equal(["code-quality"], ReviewPanelStep.Selected(2, Configured, errorOnly, reviews, true));
    }

    [Fact]
    public void Reviewers_with_a_stored_review_for_the_round_are_not_selected_again_and_acceptance_needs_criteria()
    {
        var reviews = new[] { Rev(2, "code-quality", 1), Rev(5, "code-quality", 2) };
        var previous = new ReviewDecision(1, ReviewAction.SendBack, ["2:0"], [], null);

        Assert.Equal(["acceptance"], ReviewPanelStep.Selected(2, Configured, previous, reviews, true));
        Assert.Empty(ReviewPanelStep.Selected(2, Configured, previous, reviews, false));
    }

    [Fact]
    public void History_snapshot_excludes_current_round_siblings_and_returns_null_for_round_one()
    {
        var task = new Review(1, 1, false, "task", [], [], Task: 1);
        var earlier = Rev(2, "ui", 1);
        var sibling = Rev(3, "ui", 2);
        Review[] reviews = [task, earlier, sibling];
        Assert.Null(ReviewPanelStep.EarlierHistory(1, reviews));
        var snapshot = ReviewPanelStep.EarlierHistory(2, reviews)!;
        Assert.Equal(new[] { task, earlier }, snapshot);
    }

    private static async Task<(InMemoryRunStore Store, RunContext Context, ReviewPanelStep Panel)> PreparedPanelAsync()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            Specification = new Specification(1, SpecificationOutcome.Clear, "s",
                [new Criterion("AC1", "criterion", null, CriterionCheck.Test, null)], [], []),
        };
        var config = new FactoryConfig { Reviewers = Panel(("acceptance", null), ("code-quality", null), ("ui", null)) };
        var panel = new ReviewPanelStep(store, new FakeWorkspaceProvider(), config, new RepoConfig { Review = true }, "");
        return (store, context, panel);
    }

    [Fact]
    public async Task Resumed_panel_saves_both_contracts_against_pre_round_history()
    {
        var (store, context, panel) = await PreparedPanelAsync();
        var old = new ReviewFinding(RuleSeverity.Must, null, "old.cs", 1, "old", null, "AC1");
        var sibling = old with { File = "sibling.cs" };
        await store.AddReviewAsync(context.Run.Id, new Review(1, 1, false, "old", [], [old], Task: 1));
        var owner = await store.AddReviewAsync(context.Run.Id,
            new Review(1, 2, false, "recent", [], [], Task: null) { Reviewer = "code-quality", Round = 1 });
        await store.AddReviewAsync(context.Run.Id,
            new Review(1, 3, false, "sibling", [], [sibling], Task: null) { Reviewer = "ui", Round = 2 });
        await store.AddReviewDecisionAsync(context.Run.Id, new ReviewDecision(1, ReviewAction.SendBack, [$"{owner}:0"], [], null));
        var plan = await panel.PrepareAsync(context, CancellationToken.None);
        Assert.Equal(2, plan.Round);
        Assert.Equal(new[] { "acceptance", "code-quality" }, plan.Entries.Select(e => e.Reviewer.Name));
        const string findings = "\"findings\":[{\"severity\":\"must\",\"criterion\":\"AC1\",\"file\":\"old.cs\",\"line\":9,\"problem\":\"changed\"},{\"severity\":\"should\",\"criterion\":\"AC1\",\"file\":\"sibling.cs\",\"problem\":\"sibling\"}]";
        foreach (var entry in plan.Entries)
        {
            var criteria = entry.Reviewer.Name == "acceptance" ? "\"criteria\":[{\"id\":\"AC1\",\"met\":true,\"reason\":\"ok\"}]," : "";
            await entry.Step.JudgeAsync(context, 4, "{\"summary\":\"s\"," + criteria + findings + "}", (_, _) => Task.CompletedTask, CancellationToken.None);
        }
        var saved = (await store.ListReviewsAsync(context.Run.Id)).Where(r => r.Round == 2 && r.Reviewer != "ui").ToArray();
        Assert.Equal(2, saved.Length);
        foreach (var review in saved)
        {
            Assert.False(review.Approved);
            Assert.Equal(new[] { "repeat", "new" }, review.Findings.Select(f => f.History));
            Assert.Equal(new[] { RuleSeverity.Must, RuleSeverity.Should }, review.Findings.Select(f => f.Severity));
        }
    }

    [Fact]
    public async Task First_panel_round_retry_stays_unlabeled_despite_unrelated_history()
    {
        var (store, context, panel) = await PreparedPanelAsync();
        await store.AddReviewAsync(context.Run.Id, new Review(1, 1, false, "task", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "old", null, "AC1")], Task: 1));
        var plan = await panel.PrepareAsync(context, CancellationToken.None);
        var step = plan.Entries.Single(e => e.Reviewer.Name == "code-quality").Step;
        Assert.Null(await step.JudgeAsync(context, 2, "unreadable", (_, _) => Task.CompletedTask, CancellationToken.None));
        await step.JudgeAsync(context, 3, """{"summary":"s","findings":[{"severity":"must","criterion":"AC1","file":"a.cs","problem":"new"}]}""", (_, _) => Task.CompletedTask, CancellationToken.None);
        var review = Assert.Single(await store.ListReviewsAsync(context.Run.Id), r => r.Reviewer == "code-quality");
        Assert.Equal(1, review.Round);
        Assert.Null(Assert.Single(review.Findings).History);
    }

    [Fact]
    public void A_reviewer_whose_latest_review_of_the_round_is_an_error_is_selected_again()
    {
        var errored = Rev(3, "ui", 1) with { Status = ReviewStatus.Error };
        var reviews = new[] { Rev(1, "acceptance", 1), Rev(2, "code-quality", 1) with { Status = ReviewStatus.Pass }, errored };

        Assert.Equal(["ui"], ReviewPanelStep.Selected(1, Configured, null, reviews, true));

        // The second try gave a verdict: the reviewer is done for the round.
        Assert.Empty(ReviewPanelStep.Selected(1, Configured, null, [.. reviews, Rev(4, "ui", 1)], true));
    }

    [Fact]
    public async Task A_retry_runs_only_the_reviewer_that_ended_in_error_and_stays_in_the_round()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("acceptance", null), ("code-quality", null)));
        var qualityCalls = 0;
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (IsFinalReview(call.Request)) return Task.FromResult(FinalApprove);
            if (!IsPanelReviewer(call.Request, "code-quality")) return Task.FromResult(Approve);
            return Task.FromResult(Interlocked.Increment(ref qualityCalls) == 1
                ? new AgentResult(false, "The provider did not answer.", 0, 0)
                : PanelPass);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        Assert.Equal("review panel round 1: code-quality failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);

        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "review:acceptance#1");
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded],
            executions.Where(e => e.Stage == "review:code-quality#1").Select(e => e.State));
        Assert.DoesNotContain(executions, e => e.Stage.EndsWith("#2", StringComparison.Ordinal));
        Assert.Equal([ReviewStatus.Error, ReviewStatus.Pass],
            (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Reviewer == "code-quality").Select(r => r.Status));
    }

    [Fact]
    public void CurrentRound_is_one_more_than_the_send_backs()
    {
        var sendBack = new ReviewDecision(1, ReviewAction.SendBack, ["1:0"], [], null);
        Assert.Equal(1, ReviewPanelStep.CurrentRound([]));
        Assert.Equal(2, ReviewPanelStep.CurrentRound([sendBack]));
        Assert.Equal(2, ReviewPanelStep.CurrentRound([sendBack, new ReviewDecision(2, ReviewAction.Accept, [], [], null)]));
    }
}
