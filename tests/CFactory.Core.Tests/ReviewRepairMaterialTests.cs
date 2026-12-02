namespace CFactory.Core.Tests;

public class ReviewRepairMaterialTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Contract_requires_evidenced_individual_dispositions(bool acceptance)
    {
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["7:0", "8:criterion:AC1"], ["7:1"], null);
        var prompt = ReviewerPrompt.Build("focus", "frame", decision, [], acceptance);
        Assert.Contains("original ID, resolved or unresolved disposition", prompt);
        Assert.Contains("reason based on the checked case and branch evidence", prompt);
        Assert.Contains("new Must findings and unmet criteria", prompt);
        Assert.Contains("8:criterion:AC1", prompt);
        Assert.Contains("7:1", prompt);
    }

    [Fact]
    public void Resolved_criterion_retains_its_original_reference_in_the_contract()
    {
        var review = new Review(1, 1, false, "bad", [], [],
            Criteria: [new CriterionResult("AC1", false, "Missing case proof")])
            { Id = 8, Reviewer = "acceptance", Round = 1 };
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["8:criterion:AC1"], [], null);
        var prompt = ReviewerPrompt.Build("focus", "frame", decision, [review], acceptance: true);
        Assert.Contains("8:criterion:AC1: Missing case proof", prompt);
        Assert.DoesNotContain("original ID, resolved or unresolved disposition",
            ReviewerPrompt.Build("focus", "frame", null, []));
    }

    [Fact]
    public void Only_matching_completed_repair_and_its_reviews_are_supplied()
    {
        var decision = new ReviewDecision(2, ReviewAction.SendBack, ["7:0"], [], null);
        PlanTask Repair(int number, int round, TaskState state, string description) =>
            new(number, 1, "fix", description, [], [], state, FixRound: round, Explanation: "no-change explanation");
        var tasks = new[] { Repair(1, 1, TaskState.Done, "old checklist"), Repair(2, 2, TaskState.Done, "7:0 case expected proof"), Repair(3, 2, TaskState.Pending, "pending"), Repair(4, 2, TaskState.Replaced, "replaced checklist") };
        var reviews = new[] { new Review(1, 1, true, "checked proof", [], [], Task: 2), new Review(1, 2, true, "old report", [], [], Task: 1) };
        var material = ReviewPanelStep.RepairMaterial(3, decision, tasks, reviews);
        Assert.Contains("7:0 case expected proof", material);
        Assert.Contains("checked proof", material);
        Assert.Contains("no-change explanation", material);
        Assert.DoesNotContain("old checklist", material);
        Assert.DoesNotContain("old report", material);
        Assert.DoesNotContain("pending", material);
        Assert.DoesNotContain("replaced checklist", material);
        Assert.Equal("", ReviewPanelStep.RepairMaterial(4, decision, tasks, reviews));
        Assert.Equal("", ReviewPanelStep.RepairMaterial(1, null, tasks, reviews));
        Assert.Equal("", ReviewPanelStep.RepairMaterial(3, decision with { Action = ReviewAction.Accept }, tasks, reviews));
    }
}
