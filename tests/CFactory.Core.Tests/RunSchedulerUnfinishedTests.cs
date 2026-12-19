using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unfinished_continuation_carries_only_the_latest_exploratory_hint_and_detects_stalls(bool unchanged)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxVerifyRepairs: 2, maxReplans: 1, pi: new() { DefaultModel = "model" });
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
        Assert.Equal(4, (await Implements(h.Store, run.Id)).Count);
        Assert.Equal(6, h.Commands.Requests.Count); // Two full gates and two exploratory calls.
        Assert.Single(h.Workspaces.CommitMessages);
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
