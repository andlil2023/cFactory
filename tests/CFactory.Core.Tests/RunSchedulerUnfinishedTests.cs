using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Unfinished_continuation_carries_only_the_latest_exploratory_hint_and_detects_stalls(bool unchanged, bool escalate)
    {
        var pi = new PiConfig { DefaultModel = "model" };
        if (escalate) pi.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxVerifyRepairs: 2, maxReplans: 1, pi: pi);
        h.Config.Repos["r"].PiQuickChecks.Add("focus", new("tests/Unit.csproj", "test", "FullyQualifiedName~Case"));
        h.Commands.On("dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter FullyQualifiedName~Case",
            FakeCommand.Fail(1, "  Failed Demo.Tests.Case(value: PRIVATE) [1 ms]", "   Assert.DoesNotContain() Failure: PRIVATE",
                @"   at Demo.Tests.Case() in C:\PRIVATE\UnitTests.cs:line 42"), FakeCommand.Pass());
        h.Workspaces.BlockedTree = "first";
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 5) return Approve;
            var id = $"R{Assert.Single(await Reviews(h.Store, 1)).Id}-B1";
            if (index == 3)
            {
                Assert.Contains("Historical exploratory check focus failed", call.Request.Prompt);
                Assert.Contains("Demo.Tests.Case Assert.DoesNotContain UnitTests.cs:42", call.Request.Prompt);
                Assert.DoesNotContain("PRIVATE", call.Request.Prompt);
                if (!unchanged) h.Workspaces.BlockedTree = "second";
            }
            if (index == 4)
            {
                Assert.Equal(unchanged, call.Request.Prompt.Contains("Same unfinished IDs and unchanged candidate"));
                Assert.DoesNotContain("Historical exploratory check", call.Request.Prompt);
                return Ok with { FinalText = Claim(id) };
            }
            Assert.NotNull(call.Request.RunQuickCheck);
            await call.Request.RunQuickCheck("focus", null, ct);
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] {
                new { id, status = "unfinished", justification = $"Missing proof {index}" }
            } }) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var rows = (await h.Store.ListFeedbackAsync(run.Id)).Select(f => f.Feedback)
            .Where(f => f.Reason == ReviewCheck.UnfinishedHandoffReason).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.All(rows, f => Assert.Null(f.FactoryVerification));
        var saved = AttemptFeedback.FromJson(rows[0].ToJson());
        Assert.Contains("UnitTests.cs:42", saved.DisplayDetails);
        Assert.Contains("Missing proof 2", saved.Details);
        Assert.DoesNotContain("PRIVATE", saved.ToJson());
        Assert.Null(rows[1].ExploratoryHint);
        var implementations = await Implements(h.Store, run.Id);
        var lastModel = escalate ? "strong" : "model";
        Assert.Equal(["model", "model", "model", lastModel], implementations.Select(e => e.Model));
        Assert.Equal(["model", "model", "model", "model", lastModel, "model"], h.Runner.Requests.Select(r => r.Model));
        var output = await h.Store.ListOutputAsync(implementations.Last().Id);
        var reason = $"implementation escalation: {Assert.Single(saved.UnfinishedIds!)} remained unfinished in attempts 2 and 3; this attempt uses strong.";
        Assert.Equal(escalate, output.Any(o => o.Kind == "system" && o.Text == reason));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal(6, h.Commands.Requests.Count); // Two full gates and two exploratory calls.
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Fact]
    public void Escalation_requires_consecutive_outer_attempts_and_a_common_current_blocker_not_matching_text()
    {
        var finding = new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing proof", null);
        var review = new Review(1, 12, false, "reject", [], [finding, finding], Task: 1);
        var rejected = AttemptFeedback.Create(1, ReviewFeedback.Source, ReviewFeedback.Reason, "", "", [])
            with { ReviewExecutionId = 12 };
        var first = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.UnfinishedHandoffReason, "R12-B2", "", [])
            with { ReviewExecutionId = 12, UnfinishedIds = ["R12-B1", "R12-B2"] };
        var next = first with { Attempt = 3, UnfinishedIds = ["R12-B2"] };
        var correction = next with { Reason = ReviewCheck.CorrectionRequested, UnfinishedIds = null };
        AttemptFeedback[] history = [rejected, first, correction, next];
        Assert.Equal("R12-B2", TaskReviewHandoff.RecurringUnfinished(1, 4,
            history.Select(f => AttemptFeedback.FromJson(f.ToJson())).ToList(), [review]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(2, 4, history, [review]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, history, [review with { Round = 1 }]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, history, [review, review with { ExecutionId = 15 }]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, [rejected, first, next, rejected], [review]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, [rejected, first, next with { Reason = ReviewCheck.BlockedHandoffReason }], [review]));
        foreach (var other in new[] { first with { Attempt = 3 }, first with { Attempt = 1 }, first with { ReviewExecutionId = 11 },
                     first with { UnfinishedIds = null }, first with { UnfinishedIds = ["R12-B1"] } })
            Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, [rejected, other, next], [review]));
        Assert.Null(TaskReviewHandoff.RecurringUnfinished(1, 4, history, [review with { Findings = [finding] }]));
    }

    [Fact]
    public void Same_tree_requires_the_same_review_and_exact_validated_unfinished_set()
    {
        var row = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.UnfinishedHandoffReason, "", "", [])
            with { BlockedCandidateTree = "tree", ReviewExecutionId = 12, UnfinishedIds = ["R12-B1", "R12-B2"] };
        var next = row with { Attempt = 3, UnfinishedIds = ["R12-B2", "R12-B1"] };
        Assert.True(ReviewCheck.RepeatedUnfinished(next, row));
        Assert.False(ReviewCheck.RepeatedUnfinished(next, row with { ReviewExecutionId = 13 }));
        Assert.False(ReviewCheck.RepeatedUnfinished(next, row with { UnfinishedIds = ["R12-B1"] }));
        Assert.False(ReviewCheck.RepeatedUnfinished(next, row with { UnfinishedIds = null }));
        Assert.False(ReviewCheck.RepeatedUnfinished(next with { BlockedCandidateTree = null }, row with { BlockedCandidateTree = null }));
    }

    [Fact]
    public void Late_exploratory_failure_cannot_replace_newer_result()
    {
        var history = new QuickCheckHistory();
        var first = history.Started();
        var second = history.Started();
        history.Failed(first, "old", 1, ["error CS1234: PRIVATE"]);
        Assert.Null(history.Failure);
        history.Failed(second, "latest", 1, ["error CS1235: PRIVATE", new string('x', 500)]);
        Assert.NotNull(history.Failure);
        Assert.Contains("CS1235", history.Failure);
        Assert.DoesNotContain("PRIVATE", history.Failure);
        Assert.True(history.Failure.Length < 600);
        Assert.Null(new QuickCheckHistory().Failure);
    }
}
