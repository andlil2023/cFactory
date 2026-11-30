using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewFeedbackTests
{
    private static ReviewFinding Must(string problem, string? rule = null, string? file = null, int? line = null, string? fix = null) =>
        new(RuleSeverity.Must, rule, file, line, problem, fix);

    [Fact]
    public void Feedback_lists_only_the_blocking_findings()
    {
        var verdict = new ReviewVerdict("s",
        [
            Must("P1", "server/grpc", "a.proto", 42, "F1"),
            new ReviewFinding(RuleSeverity.Should, null, "b.cs", null, "P2", "F2"),
            Must("P3"),
        ]);

        var feedback = ReviewFeedback.Create(2, verdict, ["a.proto", "b.cs"], 71);

        Assert.Equal(2, feedback.Attempt);
        Assert.Equal("review", feedback.Source);
        Assert.Equal("review-rejected", feedback.Reason);
        Assert.Equal("Review found 2 blocking findings.", feedback.Summary);
        Assert.Equal(["a.proto", "b.cs"], feedback.ChangedFiles);
        Assert.Equal("R71-B1 [server/grpc] a.proto:42\nProblem: P1\nFix: F1\n\nR71-B2 [no rule] no file\nProblem: P3", feedback.Details);
    }

    [Fact]
    public void One_blocking_finding_is_singular()
    {
        var feedback = ReviewFeedback.Create(1, new ReviewVerdict("s", [Must("P", file: "a.cs")]), ["a.cs"], 71);

        Assert.Equal("Review found 1 blocking finding.", feedback.Summary);
        Assert.Equal("R71-B1 [no rule] a.cs\nProblem: P", feedback.Details);
    }

    [Fact]
    public void Details_never_hold_a_cut_off_finding()
    {
        var problems = Enumerable.Range(0, 20).Select(i => new string((char)('a' + i), 1000)).ToList();
        var verdict = new ReviewVerdict("s", [.. problems.Select(p => Must(p))]);

        var feedback = ReviewFeedback.Create(1, verdict, [], 71);

        Assert.True(feedback.Details.Length <= AttemptFeedback.MaxDetails, $"details are {feedback.Details.Length} characters");
        var lines = feedback.Details.Split('\n');
        var shown = lines.Where(l => l.StartsWith("Problem: ", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(shown);
        Assert.Equal(problems.Take(shown.Count).Select(p => "Problem: " + p), shown);
        var hidden = 20 - shown.Count;
        Assert.True(hidden > 0);
        Assert.Equal($"({hidden} more blocking findings not shown)", lines[^1]);
    }

    [Fact]
    public void An_oversized_finding_is_cut_and_still_shown()
    {
        var problem = string.Concat(Enumerable.Range(0, 2000).Select(i => $"{i:D9}|"));
        var verdict = new ReviewVerdict("s", [Must(problem, fix: new string('f', 20_000))]);

        var feedback = ReviewFeedback.Create(1, verdict, [], 71);

        Assert.True(feedback.Details.Length <= AttemptFeedback.MaxDetails, $"details are {feedback.Details.Length} characters");
        Assert.Contains("Problem: " + problem[..1000], feedback.Details);
        Assert.Contains("… [truncated]\nFix: fff", feedback.Details);
        Assert.EndsWith("f… [truncated]", feedback.Details);
        Assert.DoesNotContain("not shown", feedback.Details);
        var lines = feedback.Details.Split('\n');
        Assert.Equal(1500, lines[1]["Problem: ".Length..].Length);
        Assert.Equal(1500, lines[2]["Fix: ".Length..].Length);
    }

    [Fact]
    public void One_finding_left_out_is_singular()
    {
        var verdict = new ReviewVerdict("s", [.. Enumerable.Range(0, 6).Select(i => Must(new string((char)('a' + i), 2000)))]);

        var feedback = ReviewFeedback.Create(1, verdict, [], 71);

        Assert.Equal("(1 more blocking finding not shown)", feedback.Details.Split('\n')[^1]);
    }

    [Fact]
    public void The_details_name_the_criterion_of_a_finding()
    {
        var verdict = new ReviewVerdict("s", [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 3, "No test.", "Add one.", "AC1")]);

        var feedback = ReviewFeedback.Create(1, verdict, ["a.cs"], 71);

        Assert.Equal("R71-B1 [no rule] a.cs:3\nCriterion: AC1\nProblem: No test.\nFix: Add one.",feedback.Details);
    }
}
