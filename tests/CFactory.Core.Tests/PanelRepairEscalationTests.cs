using CFactory.Storage;

namespace CFactory.Core.Tests;

public sealed class PanelRepairEscalationTests
{
    [Fact]
    public void Escalation_requires_the_immediate_validated_blocked_handoff_and_current_source()
    {
        var review = new Review(1, 21, false, "reject", [],
            [new(RuleSeverity.Must, null, null, null, "Missing proof", "Observe the service")], Task: 1);
        var panel = new PanelRepairRequestEvidence.ResolvedHandoff("evidence", ["42:0", "R21-B1"], new(["42:0"], []), [], review);
        var blocked = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.BlockedHandoffReason, "not evidence", "", [])
            with { BlockedIds = ["R21-B1"], ReviewExecutionId = 21 };
        var restored = AttemptFeedback.FromJson(blocked.ToJson());
        Assert.Equal("R21-B1", panel.EscalationBlocker(3, [restored]));
        Assert.Equal("42:0", panel.EscalationBlocker(3, [restored with { BlockedIds = ["42:0"] }]));
        Assert.Null(panel.EscalationBlocker(4, [restored]));
        Assert.Null(panel.EscalationBlocker(3, [restored with { ReviewExecutionId = null }]));
        Assert.Null(panel.EscalationBlocker(3, [restored with { ReviewExecutionId = 20 }]));
        Assert.Null(panel.EscalationBlocker(3, [restored with { BlockedIds = ["R20-B1"] }]));
        Assert.Null(panel.EscalationBlocker(3, [restored with { BlockedIds = ["R21-B1", "foreign:0"] }]));
        Assert.Null(panel.EscalationBlocker(3, [restored with { BlockedIds = [] }]));
        foreach (var reason in new[] { "exit-code", "provider", ReviewCheck.CorrectionExhausted, ReviewCheck.UnfinishedHandoffReason })
            Assert.Null(panel.EscalationBlocker(3, [restored with { Reason = reason }]));
        var correction = restored with { Reason = ReviewCheck.CorrectionRequested };
        Assert.Equal("R21-B1", panel.EscalationBlocker(3, [restored, correction]));
        Assert.Null(panel.EscalationBlocker(3, [restored, restored with { Source = "build", Reason = "exit-code" }]));
        Assert.Null((panel with { TaskReview = review with { ExecutionId = 22 } }).EscalationBlocker(3, [restored]));
        Assert.Null((panel with { ExpectedIds = [] }).EscalationBlocker(3, [restored]));
        var originalOnly = panel with { TaskReview = null, ExpectedIds = ["42:0"] };
        Assert.Equal("42:0", originalOnly.EscalationBlocker(2,
            [restored with { Attempt = 1, ReviewExecutionId = null, BlockedIds = ["42:0"] }]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reopened_sqlite_rebinds_escalation_to_task_local_panel_and_review_sources(bool taskReview)
    {
        var root = Directory.CreateTempSubdirectory("cf-panel-escalation-");
        var database = Path.Combine(root.FullName, "factory.db");
        try
        {
            long runId;
            string id;
            await using (var seed = new SqliteRunStore(database, TimeProvider.System))
            {
                await seed.InitializeAsync();
                var run = await seed.AddRunAsync("text", "repair", PbiSnapshot.Create("synthetic issue"));
                runId = run.Id;
                var finding = new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "Missing service proof", "Observe the service");
                var panelId = await seed.AddReviewAsync(runId, new Review(1, 9000, false, "panel", [], [finding])
                    { Reviewer = "quality", Round = 1 });
                await seed.AddTasksAsync(runId, 1, [new TaskDraft("Repair", "Fix proof", [], [], FixRound: 1)
                    { PanelAssignment = new([$"{panelId}:0"], []) }]);
                if (taskReview)
                {
                    await seed.AddReviewAsync(runId, new Review(1, 9001, false, "reject", [], [finding], Task: 1));
                    await seed.AddFeedbackAsync(runId, "implement", ReviewFeedback.Create(1, new("reject", [finding]), [], 9001), 1);
                }
                id = taskReview ? "R9001-B1" : $"{panelId}:0";
                await seed.AddFeedbackAsync(runId, "implement", AttemptFeedback.Create(2, ReviewCheck.HandoffSource,
                    ReviewCheck.BlockedHandoffReason, "Blocked", "untrusted description", [])
                    with { BlockedIds = [id], ReviewExecutionId = taskReview ? 9001 : null }, 1);
            }
            for (var restart = 0; restart < 2; restart++)
            {
                await using var reopened = new SqliteRunStore(database, TimeProvider.System);
                await reopened.InitializeAsync();
                var history = (await reopened.ListFeedbackAsync(runId, "implement", 1)).Select(f => f.Feedback).ToArray();
                var (handoff, failure) = await PanelRepairRequestEvidence.ResolveHandoffAsync(reopened, runId, 1, 1, 3, history);
                Assert.Null(failure);
                Assert.NotNull(handoff);
                Assert.Equal(id, handoff.EscalationBlocker(3, history));
                // Reopening never renews the opportunity or converts an old attempt into new evidence.
                Assert.Null(handoff.EscalationBlocker(4, history));
                Assert.Equal(taskReview ? 2 : 1, (await reopened.ListReviewsAsync(runId)).Count);
                Assert.Equal(taskReview ? 2 : 1, history.Length);
                var (missing, unavailable) = await PanelRepairRequestEvidence.ResolveHandoffAsync(reopened, runId, 1, 2, 3, history);
                Assert.Null(missing);
                Assert.NotNull(unavailable);
            }
        }
        finally { root.Delete(true); }
    }
}
