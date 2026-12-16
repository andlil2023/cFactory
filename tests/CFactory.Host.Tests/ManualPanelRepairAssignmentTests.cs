using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed class ManualPanelRepairAssignmentTests
{
    private static string Json<T>(T value) => JsonSerializer.Serialize(value);

    // Seed a completed earlier repair as well as a new panel. No scheduler loop runs while
    // the operator acts, so the queued task and decision can be observed before dispatch.
    private static async Task<(long Run, long Review, long Error)> SeedAsync(AutomaticFinalReviewRepairTests.Harness h)
    {
        await h.Store.InitializeAsync();
        var run = await h.Store.AddRunAsync("synthetic", "title", PbiSnapshot.Create("PBI"), "r", "repo", agentBackend: h.Config.AgentBackend);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Works", null, CriterionCheck.Test, null)], [], []));
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Earlier repair", "synthetic", ["AC1"], [], FixRound: 1)
        { PanelAssignment = new PanelRepairAssignment(["123:0"], []) }]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, "abc", ["a.cs"]);
        var prior = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "old", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "old problem", "fix")], Task: null)
        { Reviewer = "code-quality", Round = 1, Status = ReviewStatus.Fail });
        await h.Store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack, [$"{prior}:0"], [], "old note")
        { CarryDismissalsIntoPendingRound = true });
        var review = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "synthetic 999:42", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 2, "first", "fix"),
             new ReviewFinding(RuleSeverity.Must, null, "b.cs", 3, "second", "fix"),
             new ReviewFinding(RuleSeverity.Should, null, "c.cs", 4, "advice", "fix")], Task: null,
            Criteria: [new CriterionResult("AC1", false, "missing")])
        { Reviewer = "acceptance", Round = 2, Status = ReviewStatus.Fail });
        var error = await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "error", [], [], Task: null)
        { Reviewer = "ui", Round = 2, Status = ReviewStatus.Error });
        await h.Store.SetRunStateAsync(run.Id, RunState.ReviewFailed, "panel failed");
        return (run.Id, review, error);
    }

    private static async Task<string> SnapshotAsync(SqliteRunStore store, long id)
    {
        var tasks = await store.ListTasksAsync(id);
        var assignments = new List<PanelRepairAssignment?>();
        foreach (var task in tasks) assignments.Add(await store.GetPanelRepairAssignmentAsync(id, task.Number));
        return Json(new { Run = await store.GetRunAsync(id), Tasks = tasks, Assignments = assignments,
            Decisions = await store.ListReviewDecisionsAsync(id), Reviews = await store.ListReviewsAsync(id),
            Interventions = await store.ListInterventionsAsync(id) });
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("all")]
    [InlineData("criterion")]
    [InlineData("error")]
    public async Task Sendback_persists_decision_and_preserves_history_after_reopen(string selection)
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false);
        var (run, review, error) = await SeedAsync(h);
        var reviews = Json(await h.Store.ListReviewsAsync(run));
        var decisions = await h.Store.ListReviewDecisionsAsync(run);
        var oldDecision = Json(Assert.Single(decisions));
        var oldTask = Json(Assert.Single(await h.Store.ListTasksAsync(run)));
        var oldAssignment = Json(await h.Store.GetPanelRepairAssignmentAsync(run, 1));
        var finding0 = $"{review}:0";
        var finding1 = $"{review}:1";
        var criterion = $"{review}:criterion:AC1";
        var errorRef = $"{error}:error";
        var selected = selection switch
        {
            "partial" => new[] { finding1, criterion },
            "criterion" => new[] { criterion },
            "error" => new[] { errorRef },
            _ => new[] { finding0, finding1, criterion, errorRef }
        };
        var all = selection == "all";
        Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(run, all ? [] : selected, all, "operator note"))!.State);
        await h.ReopenAsync();
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(run))!.State);
        Assert.Equal(reviews, Json(await h.Store.ListReviewsAsync(run)));
        var after = await h.Store.ListReviewDecisionsAsync(run);
        Assert.Equal(2, after.Count);
        Assert.Equal(oldDecision, Json(after[0]));
        var decision = after[1];
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Equal(2, decision.Round);
        Assert.Equal("operator note", decision.Note);
        Assert.True(decision.CarryDismissalsIntoPendingRound);
        Assert.Equal(selected.Order(), decision.Selected.Order());
        Assert.Equal(new[] { finding0, finding1, criterion, errorRef }.Except(selected).Order(), decision.Dismissed.Order());
        var tasks = await h.Store.ListTasksAsync(run);
        Assert.Equal(oldTask, Json(tasks[0]));
        Assert.Equal(oldAssignment, Json(await h.Store.GetPanelRepairAssignmentAsync(run, 1)));
        if (selection == "error") Assert.Single(tasks);
        else
        {
            Assert.Equal(2, tasks.Count);
            var fix = Assert.Single(tasks, t => t.State == TaskState.Pending);
            Assert.Equal(2, fix.FixRound);
            Assert.Equal("Fix review findings (round 2)", fix.Title);
            Assert.Equal(new[] { "AC1" }, fix.Criteria);
            var assignment = await h.Store.GetPanelRepairAssignmentAsync(run, fix.Number);
            Assert.NotNull(assignment);
            string[] expectedFindings = selection switch
            {
                "partial" => [finding1],
                "all" => [finding0, finding1],
                _ => []
            };
            Assert.Equal(expectedFindings.Order(), assignment.Findings.Order());
            Assert.Equal(new[] { criterion }, assignment.CriterionContext);
            Assert.All(assignment.Findings.Concat(assignment.CriterionContext), reference =>
            {
                Assert.Contains(reference, decision.Selected);
                Assert.DoesNotContain(reference, decision.Dismissed);
            });
        }
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("malformed")]
    [InlineData("foreign")]
    [InlineData("limit")]
    public async Task Refusal_leaves_durable_state_unchanged(string reason)
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false, maxRounds: reason == "limit" ? 2 : 5);
        var (run, review, _) = await SeedAsync(h);
        var before = await SnapshotAsync(h.Store, run);
        string[] refs = reason switch
        {
            "empty" => [],
            "malformed" => [$"{review}:0", "not-a-reference"],
            "foreign" => [$"{review}:0", "999999:0"],
            _ => [$"{review}:0"]
        };
        var exception = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run, refs, false, "note"));
        if (reason == "limit") Assert.Contains("last review round", exception.Message);
        else if (reason != "empty") Assert.Contains("not a blocking item", exception.Message);
        await h.ReopenAsync();
        Assert.Equal(before, await SnapshotAsync(h.Store, run));
    }
}
