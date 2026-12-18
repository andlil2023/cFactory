using System.Text.Json;
using Xunit.Abstractions;

namespace CFactory.Core.Tests;

public sealed class ContinuationEvidenceTests(ITestOutputHelper output)
{
    [Fact]
    public void Focus_keeps_the_review_and_actionable_failure_beyond_the_old_eight_row_window()
    {
        var review = AttemptFeedback.Create(1, ReviewFeedback.Source, ReviewFeedback.Reason, "active", "Keep this finding", [])
            with { ReviewExecutionId = 12 };
        var unfinished = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.UnfinishedHandoffReason,
            "unfinished", "Missing boundary proof", []) with { ReviewExecutionId = 12 };
        var checks = Enumerable.Range(1, 10).Select(n => AttemptFeedback.Create(3, "test", "exit-code", "failed",
            $"failure {n}", ["src/Cart.cs"]) with { FactoryVerification = Enumerable.Range(1, 12)
                .Select(i => new VerifyResult($"check-{i}", i < 12, i < 12 ? 0 : 1, TimeSpan.FromSeconds(i))).ToArray() }).ToArray();
        var noEdit = AttemptFeedback.Create(4, "implement", "no-changes", "No change", "", []);
        AttemptFeedback[] history = [review, unfinished, .. checks, noEdit];
        var goals = new TaskCompletionGoals(1, 1, [], [], null, [], [], null, []);
        var focused = ImplementStep.RepairHistory(history, true, goals).ToArray();
        Assert.Equal([review, unfinished, checks[^1], noEdit], focused);
        var previous = AttemptFeedback.ToJsonArray(ImplementStep.RepairHistory(history, true));
        var next = AttemptFeedback.ToJsonArray(focused);
        output.WriteLine($"previous_attempts: {previous.Length} -> {next.Length} UTF-16 units");
        Assert.True(next.Length < previous.Length / 2);
        Assert.Equal(13, history.Length);
        Assert.Equal(12, checks[0].FactoryVerification!.Count);
        var replacement = review with { ReviewExecutionId = 42, Attempt = 5 };
        Assert.Equal(replacement, Assert.Single(ImplementStep.ContinuationHistory([.. history, replacement])));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"task\":1,\"owner\":1,\"prerequisite\":\"schema\",\"whyBefore\":\"incompatible\"}")]
    [InlineData("{\"task\":1,\"owner\":2,\"owner\":null,\"prerequisite\":\"schema\",\"whyBefore\":\"incompatible\"}")]
    [InlineData("{\"task\":1,\"owner\":2,\"prerequisite\":\"schema\",\"whyBefore\":\" \"}")]
    public void Bad_or_unsubstantiated_annotations_cannot_create_or_erase_blockers(string annotation)
    {
        var json = $$"""{"findings":[{"severity":"must","problem":"save fails","origin":"regression","regression":{"trigger":"save","failure":"value lost"},"planConflict":{{annotation}}}]}""";
        var finding = Assert.Single(ReviewVerdict.Parse(json, [])!.Findings);
        Assert.Equal(RuleSeverity.Must, finding.Severity);
        Assert.Null(finding.PlanConflict);
        var unsupported = JsonSerializer.Serialize(new { findings = new[] { new { severity = "must", problem = "unsupported",
            planConflict = new { task = 1, owner = 2, prerequisite = "schema", whyBefore = "cannot reload older rows" } } } });
        Assert.Null(Assert.Single(ReviewVerdict.Parse(unsupported, [])!.Findings).PlanConflict);
        Assert.True(ReviewVerdict.Parse(unsupported, [])!.Approved);
    }
}
