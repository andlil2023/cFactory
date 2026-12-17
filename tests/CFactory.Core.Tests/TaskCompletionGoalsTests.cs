using System.Text.Json;

namespace CFactory.Core.Tests;

public sealed class TaskCompletionGoalsTests
{
    [Fact]
    public async Task Reconstructs_owned_goals_from_task_specification_and_authoritative_review()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "r");
        using var plan = JsonDocument.Parse("""
            [{"title":"Owner","criteria":["AC1","AC2","AC3"],"evidence":{"criterion":"AC1","condition":"Boundary","expected":"Reject invalid",
              "fixtureFiles":["tests/Boundary.cs"],"requiredCases":[{"project":"tests/Boundary.csproj","method":"Boundary.Reject","caseName":"Reject(n: 0)"}]}},
             {"title":"Other","criteria":["AC4"]}]
            """);
        var ids = new[] { "AC1", "AC2", "AC3", "AC4" };
        await store.AddTasksAsync(run.Id, 1, TaskPlan.Read(plan.RootElement, ids, ids.ToHashSet(), 2)!);
        await store.AddSpecificationAsync(run.Id, new(7, SpecificationOutcome.Proceeded, "fixture", [
            new("AC1", "Reject invalid", "PBI", CriterionCheck.Test, "Run the integration case", new("input", "unknown", "missing", "integration", "Owner")),
            new("AC2", "Document input", "PBI", CriterionCheck.Review, "Inspect docs"),
            new("AC3", "Wall-clock observation", "PBI", CriterionCheck.Manual, "Measure on a provisioned machine"),
            new("AC4", "Other task behavior", "PBI", CriterionCheck.Test, "Run unrelated test")], [
                new(GapSeverity.Blocking, "AC1", "Version unspecified", "Keep v1", Accepted: true),
                new(GapSeverity.Note, "AC4", "Other task constraint", null)], []));
        await store.AddInterventionAsync(run.Id, "retry", "Keep v1 behavior for AC1.");
        var tasks = await store.ListTasksAsync(run.Id);
        var blocker = new ReviewFinding(RuleSeverity.Must, null, "src/Input.cs", 1, "State must remain unchanged", "Assert storage stays unchanged");
        var supersededReview = new Review(1, 41, false, "old", [], [blocker with { Problem = "Superseded failure" }], Task: tasks[0].Number);
        var review = new Review(2, 42, false, "new", [], [blocker], Task: tasks[0].Number);
        await store.AddReviewAsync(run.Id, supersededReview);
        await store.AddReviewAsync(run.Id, review);
        var rejection = AttemptFeedback.Create(2, ReviewFeedback.Source, ReviewFeedback.Reason, "review rejected", null, []) with { ReviewExecutionId = 42 };
        await store.AddFeedbackAsync(run.Id, "implement", rejection, tasks[0].Number);
        var reopen = new RunContext(run, ".") { Scope = new(tasks[0], 1, 2, tasks, null), TaskNumber = tasks[0].Number,
            Specification = await store.GetSpecificationAsync(run.Id) };
        var previous = (await store.ListFeedbackAsync(run.Id, "implement", tasks[0].Number)).Select(row => row.Feedback).ToArray();
        var resolved = TaskReviewHandoff.ForDispatch(reopen.TaskNumber, previous, await store.ListReviewsAsync(run.Id));
        var goals = TaskCompletionGoals.From(reopen, resolved!.Review, decisions: await OperatorDecisions.RecordsAsync(store, run.Id))!;
        Assert.Equal(7, goals.SpecificationExecution);
        Assert.Equal([CriterionCheck.Test, CriterionCheck.Review, CriterionCheck.Manual], goals.Criteria.Select(c => c.Check));
        Assert.Equal("Measure on a provisioned machine", goals.Criteria[2].How);
        Assert.Equal("integration", goals.Criteria[0].Verification!.Level);
        Assert.Equal("tests/Boundary.cs", Assert.Single(goals.PlannedEvidence!.FixtureFiles!));
        Assert.Equal("Reject(n: 0)", Assert.Single(goals.PlannedEvidence.RequiredCases!).CaseName);
        Assert.Equal("Keep v1", Assert.Single(goals.Constraints).Assumption);
        Assert.Equal("R42-B1", Assert.Single(goals.CurrentReview).Id);
        Assert.DoesNotContain("Superseded failure", goals.Prompt());
        Assert.DoesNotContain("Other task", goals.Prompt());
        Assert.Contains("Keep v1 behavior for AC1", goals.Prompt());
        Assert.Null(TaskReviewHandoff.ForDispatch(reopen.TaskNumber, previous, [supersededReview])!.Review);
        Assert.Null(TaskReviewHandoff.ForDispatch(reopen.TaskNumber, [], [review])!.Review);
        Assert.Equal("AC4", Assert.Single(TaskCompletionGoals.From(new RunContext(run, ".")
        {
            Scope = new(tasks[1], 2, 2, tasks, null), Specification = reopen.Specification
        })!.Criteria).Id);
    }

    [Fact]
    public void Panel_criterion_context_and_legacy_tasks_do_not_create_execution_requirements()
    {
        var task = new PlanTask(2, 1, "Clarify", "legacy task", ["AC1"], [], FixRound: 1,
            Evidence: new("AC1", "on a real machine", "observe duration") { FixtureFiles = ["legacy/example.cs"] });
        var context = new RunContext(null!, ".") { TaskNumber = 2, Scope = new(task, 1, 1, [task], null),
            Specification = new(7, SpecificationOutcome.Clear, "fixture", [new("AC1", "observe", null, CriterionCheck.Manual, "human observation")], [], []) };
        var goals = TaskCompletionGoals.From(context, panel: new([], ["R1:C:AC1"]))!;
        Assert.False(goals.HasExecutionRequests);
        Assert.False(goals.Actionable);
        Assert.Empty(goals.Panel!.Findings);
        Assert.Equal("R1:C:AC1", Assert.Single(goals.Panel.CriterionContext));
        context.Specification = null;
        context.Scope = context.Scope with { Task = task with { Evidence = null } };
        Assert.Equal("", TaskCompletionGoals.From(context)!.Prompt());
    }
}
