using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TaskGoalDisplayTests
{
    [Fact]
    public void Assigned_criteria_use_factory_goal_selection_and_preserve_missing_authority()
    {
        var task = new PlanTask(1, 1, "task", "", ["ac1", "AC2"], []);
        var spec = new Specification(42, SpecificationOutcome.Clear, "", [
            new Criterion("AC1", "Required behavior", null, CriterionCheck.Test, "unit test"),
            new Criterion("AC3", "Other task", null, CriterionCheck.Review, null)], [], []);
        var goals = TaskGoalDisplay.From(task, spec)!;
        Assert.Equal(42, goals.SpecificationExecution);
        Assert.Equal(new TaskGoalCriterion("ac1", "Required behavior", "Test", "unit test"), goals.Criteria[0]);
        Assert.Equal(new TaskGoalCriterion("AC2", null, null, null), goals.Criteria[1]);
        Assert.All(TaskGoalDisplay.From(task, null)!.Criteria, c => Assert.Null(c.Text));
    }

    [Fact]
    public void Ambiguous_criteria_and_final_suite_repairs_do_not_gain_authority()
    {
        var task = new PlanTask(1, 1, "task", "", ["AC1"], []);
        var criterion = new Criterion("AC1", "One", null, CriterionCheck.Test, null);
        var spec = new Specification(42, SpecificationOutcome.Clear, "", [criterion, criterion with { Text = "Two" }], [], []);
        Assert.Null(TaskGoalDisplay.From(task, spec)!.Criteria.Single().Text);
        var repair = task with { Evidence = new TaskEvidence("", "", "") { RequiredTests = ["Test"] } };
        Assert.Null(TaskGoalDisplay.From(repair, spec));
    }
}
