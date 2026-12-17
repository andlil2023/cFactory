using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Rechecked_cases_stop_before_a_fourth_edit_and_use_only_eligible_recovery(int budget)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAttempts: 5, maxReplans: budget);
        h.Workspaces.Snapshots = ["A", "B", "C", "D", "E"];
        AnswerReviewReplan(h, Investigation("Save"), (_, _) => Task.FromResult(Replanned("""{"solvable":false,"reason":"Operator must select a storage boundary."}""")),
            async (_, _) =>
            {
                if ((await h.Store.ListInterventionsAsync(1)).Count == 0) await h.Store.AddInterventionAsync(1, "retry", "Keep transactional storage");
                return Ok;
            }, failingTasks: [1]);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var edits = await Implements(h.Store, run.Id);
        Assert.Equal(3, edits.Count);
        Assert.Equal(3, (await Reviews(h.Store, run.Id)).Count);
        var rejection = (await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Last().Feedback;
        var stall = Assert.IsType<ReviewStall>(AttemptFeedback.FromJson(rejection.ToJson()).Stall);
        Assert.Equal($"R{rejection.ReviewExecutionId}-B1", Assert.Single(stall.OutstandingIds));
        var output = await h.Store.ListOutputAsync(edits.Last().Id);
        Assert.Contains(output, o => o.Text.Contains("review-stall:") && o.Text.Contains("2/5"));
        Assert.Contains(output, o => o.Text.Contains($"lifetime budget used 0/{budget}"));
        Assert.Equal(budget, h.Runner.Requests.Count(IsReplan));
        if (budget != 0)
        {
            var prompt = h.Runner.Requests.Single(IsReplan).Prompt;
            Assert.Contains("Do not retry the same strategy", prompt);
            Assert.Contains("Synthetic repair", prompt);
            Assert.Contains("Keep transactional storage", prompt);
            Assert.Contains("saved total", prompt);
        }
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
    }

    [Fact]
    public async Task Panel_repair_stall_retains_assignment_and_stops_without_an_ineligible_replan()
    {
        await using var h = new Harness(review: true, maxAttempts: 5, maxReplans: 2, reviewers: Panel(("code-quality", null)));
        var fixing = false;
        h.Workspaces.Snapshots = ["A", "B", "C", "D", "E", "F"];
        Answer(h, Investigation("Save"), async (call, _, _) =>
        {
            if (call.Request.Role == "implement") return Ok with { FinalText = PanelReply.Success(call.Request) };
            if (IsPanelReviewer(call.Request, "code-quality")) return PanelMust;
            if (!fixing) return Approve;
            var last = (await h.Store.ListReviewsAsync(1)).LastOrDefault(r => r.Task == 2);
            return last is null ? Reject : StillFails(last.ExecutionId);
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var id = await ReviewIdOfAsync(h, run.Id, "code-quality");
        fixing = true;
        await h.Scheduler.FixAsync(run.Id, [$"{id}:0"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(3, executions.Count(e => e.Task == 2 && e.Stage == "implement"));
        Assert.Equal(3, executions.Count(e => e.Task == 2 && e.Stage == "review"));
        Assert.DoesNotContain(executions, e => e.Stage.StartsWith("replan"));
        Assert.Contains("Unchanged review cases", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.All(h.Runner.Requests.Where(r => r.Role == "implement").Skip(1), r => Assert.Contains($"{id}:0", PanelReply.Ids(r)));
    }

    [Fact]
    public void Reordered_links_must_cover_the_whole_set_and_confirm_the_same_observed_failures()
    {
        var initial = new ReviewFinding(RuleSeverity.Must, null, "save.cs", 1, "save", "repair");
        ReviewFinding Link(string id, string trigger) => initial with { Origin = "unresolved", Recheck = new(id, trigger, "wrong value") };
        var first = new Review(1, 10, false, "reject", [], [initial, initial], Task: 1);
        var middle = new Review(2, 20, false, "reject", [], [Link("R10-B2", "two"), Link("R10-B1", "one")], Task: 1);
        var a = Link("R20-B2", "one");
        var b = Link("R20-B1", "two");
        var current = new Review(3, 30, false, "reject", [], [a, b], Task: 1);
        AttemptFeedback RejectAt(int n) => AttemptFeedback.Create(n, "review", "review-rejected", "bad", "", []) with { ReviewExecutionId = 10 * n };
        AttemptFeedback[] feedback = [RejectAt(1), RejectAt(2)];
        ReviewStall? Detect(Review review) => ReviewStall.Detect(review, [first, middle], feedback, "original approach", "changed code");
        var stall = Assert.IsType<ReviewStall>(Detect(current));
        Assert.Equal("changed code", stall.RepairDelta);
        Assert.Equal(["R30-B1", "R30-B2"], stall.OutstandingIds);
        Assert.Null(Detect(current with { Findings = [a] }));
        Assert.Null(Detect(current with { Findings = [a, initial with { Origin = "regression" }] }));
        Assert.Null(Detect(current with { Findings = [a, a] }));
        Assert.Null(Detect(current with { Findings = [a, b with { Recheck = null }] }));
        Assert.Null(Detect(current with { Findings = [a, Link("R10-B1", "two")] }));
        Assert.Null(Detect(current with { Findings = [a, Link("R20-B1", "new case")] }));
        Assert.Null(Detect(current with { Attempt = 4 }));
        Assert.Null(Detect(current with { Approved = true }));
        foreach (var reason in new[] { "exit-code", "timeout", "provider", "blocked-handoff" })
        {
            feedback[1] = RejectAt(2) with { Reason = reason };
            Assert.Null(Detect(current));
        }
    }
}
