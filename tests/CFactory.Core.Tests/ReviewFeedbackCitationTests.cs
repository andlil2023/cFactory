using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewFeedbackCitationTests
{
    private static ReviewFinding Must(string problem, string? rule = null, string? fix = null) =>
        new(RuleSeverity.Must, rule, null, null, problem, fix);

    [Fact]
    public void Recognizes_created_multiline_blocks_truncation_and_footer()
    {
        var first = new ReviewFinding(RuleSeverity.Must, "rule] with\nnewline", "path\npart", 3,
            new string('p', 2000), new string('f', 2000), "criterion\ncontinued");
        var findings = new[] { first }.Concat(Enumerable.Range(0, 10).Select(_ => Must(new string('x', 1000)))).ToArray();
        var details = ReviewFeedback.Create(1, new ReviewVerdict("s", findings), [], 99).Details;
        Assert.Contains("… [truncated]", details);
        Assert.Contains("R99-B2 [", details);
        Assert.Contains("not shown)", details);
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId(details));
        var withoutFix = ReviewFeedback.Create(1, new ReviewVerdict("s", [Must("problem", "a\nb")]), [], 42).Details;
        Assert.Equal(42L, ReviewFeedback.LeadingExecutionId(withoutFix));
    }

    [Fact]
    public void Later_problem_candidate_after_marker_in_location_is_recognized()
    {
        var finding = new ReviewFinding(RuleSeverity.Must, "rule", "file\nProblem: " + new string('x', 1501), null, "real problem", null);
        var details = ReviewFeedback.Create(1, new ReviewVerdict("s", [finding]), [], 99).Details;
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId(details));
    }

    [Fact]
    public void Incomplete_following_header_is_not_a_boundary_but_can_be_header_data()
    {
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B1 [rule] file\nProblem: p\n\nR99-B2 [" + new string('x', 1501)));
        var finding = new ReviewFinding(RuleSeverity.Must, "rule\n\nR99-B2 [embedded", "file", null, "real problem", null);
        var details = ReviewFeedback.Create(1, new ReviewVerdict("s", [finding]), [], 99).Details;
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId(details));
    }

    [Fact]
    public void Closing_footer_after_parenthesized_problem_paragraph_is_recognized()
    {
        var paragraph = "\n\n(example)";
        var problem = paragraph + new string('p', 1500 - paragraph.Length);
        var findings = new[] { Must(problem), Must(new string('x', 2000), new string('r', 7000)) };
        var details = ReviewFeedback.Create(1, new ReviewVerdict("s", findings), [], 99).Details;
        Assert.EndsWith("(1 more blocking finding not shown)", details);
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId(details));
    }

    [Fact]
    public void Footer_shaped_fix_is_not_discarded()
    {
        var paragraph = "\n\n(example)";
        var problem = paragraph + new string('p', 1500 - paragraph.Length);
        var fix = "\n\n(1 more blocking finding not shown)";
        var details = ReviewFeedback.Create(1, new ReviewVerdict("s", [Must(problem, fix: fix)]), [], 99).Details;
        Assert.EndsWith("\nFix: " + fix, details);
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId(details));
    }

    [Fact]
    public void Rejects_prose_missing_blocks_and_over_limit_problem()
    {
        Assert.Null(ReviewFeedback.LeadingExecutionId(null));
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B2 [rule] file\nProblem: text"));
        Assert.Null(ReviewFeedback.LeadingExecutionId("Some prose cites R99-B1 [rule] file\nProblem: text"));
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B1 [rule] file\n\nR99-B2 [rule] file\nCriterion: AC1"));
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B1 [reference] is still unresolved\n\nFollow-up:\nProblem: " + new string('x', 1501)));
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B1 [rule] file\nProblem: " + new string('x', AttemptFeedback.MaxDetails)));
        Assert.Equal(99L, ReviewFeedback.LeadingExecutionId("R99-B1 [rule] file\nProblem: " + new string('x', 1500)));
        Assert.Null(ReviewFeedback.LeadingExecutionId("R99-B1 [rule] file\nProblem: p\nFix: " + new string('x', 1501)));
    }
}
