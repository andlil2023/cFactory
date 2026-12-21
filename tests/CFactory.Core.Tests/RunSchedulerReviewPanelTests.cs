using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>The acceptance review of the panel after the last task: when it runs, what it is given, and how its verdict ends the run.</summary>
public partial class RunSchedulerTests
{
    private const string FinalApproveJson =
        """{"approved":true,"summary":"fits","criteria":[{"id":"AC1","met":true,"reason":"done"}],"findings":[]}""";

    private static readonly AgentResult FinalApprove = new(true, null, 5, 3, FinalApproveJson);

    // The agent claims approval, the factory counts the unmet criterion.
    private static readonly AgentResult FinalUnmet = new(true, null, 5, 3,
        """{"approved":true,"summary":"gap","criteria":[{"id":"AC1","met":false,"reason":"not wired up"}],"findings":[]}""");

    private static readonly AgentResult FinalMust = new(true, null, 5, 3,
        """{"approved":false,"summary":"clash","criteria":[{"id":"AC1","met":true,"reason":"ok"}],"findings":[{"severity":"must","problem":"P"}]}""");

    private static bool IsFinalReview(AgentRequest request) =>
        request.Role == "review" && request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
        && request.Prompt.Contains("You are the acceptance reviewer", StringComparison.Ordinal);

    private static async Task<List<AgentExecution>> FinalReviews(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "review:acceptance#1")];

    /// <summary>Answers the task reviews with Approve and the acceptance review with the given answers (the last one repeats).</summary>
    private static void AnswerFinal(Harness h, AgentResult investigation, params AgentResult[] finals)
    {
        var count = -1;
        Answer(h, investigation, (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            if (!IsFinalReview(call.Request)) return Task.FromResult(Approve);
            return Task.FromResult(finals[Math.Min(Interlocked.Increment(ref count), finals.Length - 1)]);
        });
    }

    [Fact]
    public async Task A_run_with_two_tasks_gets_a_final_review_before_it_succeeds()
    {
        await using var h = new Harness(review: true, reviewModel: "opus");
        h.Workspaces.BaseDiff = "diff --git a/whole.txt b/whole.txt";
        AnswerFinal(h, Investigation("First", "Second"), FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var execution = Assert.Single(await FinalReviews(h.Store, run.Id));
        Assert.Null(execution.Task);
        Assert.Equal("opus", execution.Model);
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        var request = Assert.Single(h.Runner.Requests, IsFinalReview);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal("opus", request.Model);
        Assert.Equal((await h.Store.GetRunAsync(run.Id))!.WorktreePath, request.WorkingDirectory);
        Assert.Contains("diff --git a/whole.txt b/whole.txt", request.Prompt);
        Assert.Contains("diff-base", h.Workspaces.Calls);

        var final = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
        Assert.True(final.Approved);
        Assert.Equal("acceptance", final.Reviewer);
        Assert.Equal(1, final.Round);
        Assert.Equal(execution.Id, final.ExecutionId);
        Assert.Equal([new CriterionResult("AC1", true, "done")], final.Criteria);
    }

    [Fact]
    public async Task A_run_with_one_task_and_no_re_plan_gets_a_final_review()
    {
        await using var h = new Harness(review: true);
        AnswerFinal(h, Investigation("Only task"), FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Single(await FinalReviews(h.Store, run.Id));
        Assert.Single(h.Runner.Requests, IsFinalReview);
        Assert.Contains("diff-base", h.Workspaces.Calls);
        Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
    }

    [Fact]
    public async Task A_run_without_a_specification_gets_no_final_review()
    {
        await using var h = new Harness(review: true, investigate: false);
        Answer(h, Investigation("Only task"), (call, _, _) =>
            Task.FromResult(call.Request.Role == "review" ? Approve : Ok));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Empty(await FinalReviews(h.Store, run.Id));
        Assert.DoesNotContain(h.Runner.Requests, IsFinalReview);
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
    }

    [Fact]
    public async Task A_run_with_one_task_and_a_re_plan_gets_a_final_review()
    {
        await using var h = new Harness(review: true);
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement")
                return h.Store.AddReplanAsync(1, new Replan(2, 1, 0, true, "r", ["AC1"])).ContinueWith(_ => Ok);
            return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Single(await FinalReviews(h.Store, run.Id));
        Assert.Contains("<replan_met>", Assert.Single(h.Runner.Requests, IsFinalReview).Prompt);
    }

    [Fact]
    public async Task A_criterion_reported_met_by_the_re_plan_that_the_final_review_rejects_is_logged()
    {
        await using var h = new Harness(review: true);
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement")
                return h.Store.AddReplanAsync(1, new Replan(2, 1, 0, true, "r", ["AC1"])).ContinueWith(_ => Ok);
            return Task.FromResult(IsFinalReview(call.Request) ? FinalUnmet : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        var execution = Assert.Single(await FinalReviews(h.Store, run.Id));
        var lines = (await OutputOf(h.Store, execution)).Where(o => o.Kind == "system").Select(o => o.Text);
        Assert.Contains("review:acceptance#1: criterion AC1 reported met by the re-plan is not met: not wired up", lines);
    }

    [Fact]
    public async Task A_criterion_reported_met_that_the_final_review_accepts_is_not_logged()
    {
        await using var h = new Harness(review: true);
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role == "implement")
                return h.Store.AddReplanAsync(1, new Replan(2, 1, 0, true, "r", ["AC1"])).ContinueWith(_ => Ok);
            return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove : Approve);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var execution = Assert.Single(await FinalReviews(h.Store, run.Id));
        var lines = (await OutputOf(h.Store, execution)).Where(o => o.Kind == "system").Select(o => o.Text);
        Assert.DoesNotContain(lines, t => t.Contains("reported met by the re-plan"));
    }

    [Fact]
    public async Task A_repository_with_review_off_gets_no_final_review()
    {
        await using var h = new Harness(review: false);
        AnswerFinal(h, Investigation("First", "Second"), FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Empty(await FinalReviews(h.Store, run.Id));
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
    }

    [Fact]
    public async Task A_rejected_final_review_ends_the_run_ReviewFailed_and_keeps_the_commits_and_the_worktree()
    {
        await using var h = new Harness(startLoop: false, review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        var run = await h.SubmitRepoRunAsync();
        const string integration = "Observe the order at the storage boundary after saving through the application.";
        const string missingObservation = "The assertion checks the request wrapper but never observes the order written to storage.";
        const string candidate = """
            diff --git a/OrderTests.cs b/OrderTests.cs
            @@ -20,0 +21,8 @@
            +    [Fact]
            +    public void Saves_order_through_application()
            +    {
            +        var order = new Order(42);
            +        var saveRequest = new SaveRequest(order);
            +        app.Save(saveRequest);
            +        Assert.Equal(order, saveRequest.Order);
            +    }
            """;
        h.Workspaces.Diff = h.Workspaces.BaseDiff = candidate;
        Answer(h, Ok with { FinalText = $$"""
            {"summary":"Split the order change","criteria":[
              {"id":"AC1","text":"Validate the order before saving.","check":"test"},
              {"id":"AC2","text":"{{integration}}","check":"test"},
              {"id":"AC3","text":"Confirm the storage adapter is registered.","check":"review"}
            ],"gaps":[],"tasks":[
              {"title":"Order application","description":"Implement validation and construct the save request.","criteria":["AC1","AC3"]},
              {"title":"Order storage","description":"Wire application saves to storage.","criteria":["AC2"]}
            ]}
            """ }, async (call, _, _) =>
        {
            if (call.Request.Role != "review") return Ok;
            if (!IsFinalReview(call.Request)) return Approve;

            // Check that the approvals exist at dispatch, not just by the time the run ends.
            var approvals = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task is not null).ToArray();
            Assert.Equal(new int?[] { 1, 2 }, approvals.Select(r => r.Task).Order());
            Assert.All(approvals, approval => Assert.True(approval.Approved));
            var prompt = call.Request.Prompt;
            AssertObservableProofGuidance(prompt);
            Assert.Contains("Review the whole change on the branch", prompt);
            Assert.Contains(integration, prompt);
            Assert.Contains(candidate, prompt);
            var verifyBlock = prompt.Split("<verify>")[1].Split("</verify>")[0];
            Assert.Contains($"- test: {Test}", verifyBlock);
            Assert.Contains("its listed commands have passed", prompt);
            Assert.Contains("A passing command alone does not establish a specific obligation", prompt);
            return Ok with { FinalText = $$"""
                {"approved":true,"summary":"Integration proof missing","criteria":[
                  {"id":"AC1","met":true,"reason":"Local validation verified"},
                  {"id":"AC2","met":false,"reason":"{{missingObservation}}"},
                  {"id":"AC3","met":true,"reason":"Adapter registration inspected"}
                ],"findings":[]}
                """ };
        });

        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        var taskReviews = RequestsOf(h, "review").Where(r => !IsFinalReview(r)).ToArray();
        Assert.Equal(2, taskReviews.Length);
        var scoped = taskReviews[0].Prompt;
        Assert.Contains("AC1", TaskBlockOf(scoped));
        Assert.Contains("AC3", TaskBlockOf(scoped));
        Assert.DoesNotContain("AC2", TaskBlockOf(scoped));
        Assert.Contains("AC2", TaskBlockOf(taskReviews[1].Prompt));
        Assert.All(taskReviews, request =>
        {
            AssertObservableProofGuidance(request.Prompt);
            Assert.Contains(candidate, request.Prompt);
            Assert.Contains("\"Name\":\"test\",\"Passed\":true", request.Prompt);
            Assert.Contains("A configured command's success does not prove a specific assertion", request.Prompt);
        });

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("review panel round 1: acceptance failed", stored.FailureReason);
        Assert.All(await h.Store.ListTasksAsync(run.Id), t => Assert.Equal(TaskState.Done, t.State));
        Assert.Equal(2, h.Workspaces.CommitMessages.Count);
        Assert.Empty(h.Workspaces.Removed);
        Assert.NotNull(stored.WorktreePath);
        Assert.Single(await FinalReviews(h.Store, run.Id));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage is "replan");
        var review = (await h.Store.ListReviewsAsync(run.Id)).Single(r => r.Task is null);
        Assert.False(review.Approved);
        Assert.Equal(ReviewStatus.Fail, review.Status);
        var unmet = Assert.Single(review.Criteria!, c => !c.Met);
        Assert.Equal("AC2", unmet.Id);
        Assert.Equal(missingObservation, unmet.Reason);
    }

    [Fact]
    public async Task A_must_finding_rejects_the_final_review_even_when_every_criterion_is_met()
    {
        await using var h = new Harness(review: true);
        AnswerFinal(h, Investigation("First", "Second"), FinalMust);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        Assert.Equal("review panel round 1: acceptance failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    [Fact]
    public async Task An_unreadable_final_verdict_is_asked_for_once_more()
    {
        using var rules = new TempRules(("general.md", GeneralRule));
        await using var h = new Harness(review: true, rulesFolder: rules.Folder);
        AnswerFinal(h, Investigation("First", "Second"), Unreadable, FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await FinalReviews(h.Store, run.Id);
        Assert.Equal([1, 2], executions.Select(e => e.Attempt));
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], executions.Select(e => e.State));
        var requests = h.Runner.Requests.Where(IsFinalReview).ToArray();
        Assert.Equal(2, requests.Length);
        for (var i = 0; i < requests.Length; i++)
            await AssertReviewReceiptAsync(h, executions[i], requests[i], ["general"], "acceptance", round: 1);
        var final = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
        Assert.Equal(2, final.Attempt);
        Assert.Equal(executions[1].Id, final.ExecutionId);
    }

    [Fact]
    public async Task Two_unreadable_final_verdicts_end_the_run_ReviewFailed_with_an_error_row()
    {
        await using var h = new Harness(review: true);
        AnswerFinal(h, Investigation("First", "Second"), Unreadable);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        Assert.Equal("review panel round 1: acceptance failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(2, (await FinalReviews(h.Store, run.Id)).Count);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
        Assert.Equal(ReviewStatus.Error, error.Status);
    }
}
