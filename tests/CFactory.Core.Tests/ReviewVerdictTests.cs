using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewVerdictTests
{
    private static readonly IReadOnlyList<Rule> Given =
    [
        new("naming", RuleKind.Coding, RuleSeverity.Should, [], [], "Name things well."),
        new("server/grpc", RuleKind.Review, RuleSeverity.Must, [], [], "Never renumber fields."),
    ];

    private static ReviewVerdict Parse(string text) =>
        ReviewVerdict.Parse(text, Given) ?? throw new Xunit.Sdk.XunitException($"No verdict from: {text}");

    private static string WithFinding(string finding) => $"{{\"summary\":\"s\",\"findings\":[{finding}]}}";

    [Fact]
    public void A_bare_object_parses()
    {
        var verdict = Parse(
            "{\"summary\":\"s\",\"findings\":[{\"severity\":\"must\",\"rule\":null,\"file\":\"a.cs\",\"line\":3,\"problem\":\"p\",\"fix\":\"f\"}]}");

        Assert.Equal("s", verdict.Summary);
        Assert.Equal(new ReviewFinding(RuleSeverity.Should, null, "a.cs", 3, "p", "f"), Assert.Single(verdict.Findings));
        Assert.True(verdict.Approved);
    }

    [Fact]
    public void No_findings_approves()
    {
        var verdict = Parse("{\"summary\":\"fine\",\"findings\":[]}");

        Assert.Equal("fine", verdict.Summary);
        Assert.Empty(verdict.Findings);
        Assert.True(verdict.Approved);
    }

    [Fact]
    public void A_lead_in_sentence_and_a_code_fence_are_tolerated()
    {
        var verdict = Parse(
            "Here is my verdict:\n```json\n{\"summary\":\"s\",\"findings\":[{\"severity\":\"should\",\"problem\":\"p\"}]}\n```\n");

        Assert.Equal("p", Assert.Single(verdict.Findings).Problem);
    }

    [Fact]
    public void Quoted_json_before_the_verdict_is_not_the_verdict()
    {
        var verdict = Parse(
            "The diff contains {\"findings\":[]} which is odd.\n{\"summary\":\"s\",\"findings\":[{\"severity\":\"must\",\"problem\":\"p\"}]}");

        Assert.Equal("p", Assert.Single(verdict.Findings).Problem);
        Assert.True(verdict.Approved);
    }

    [Theory]
    [InlineData(false, "must", "NAMING", "naming", true)]
    [InlineData(false, "should", "SERVER/grpc", "server/grpc", false)]
    [InlineData(true, "must", "NAMING", "naming", true)]
    [InlineData(true, "should", "SERVER/grpc", "server/grpc", false)]
    public void A_supplied_rule_wins_even_with_a_scoped_criterion_or_late_label(
        bool repair, string severity, string cited, string canonical, bool approved)
    {
        var verdict = ReviewVerdict.Parse(WithFinding(
            $$"""{"severity":"{{severity}}","rule":"{{cited}}","criterion":"AC1","origin":"late","problem":"p"}"""),
            Given, repair, hasBaseline: true, criteria: ["AC1"])!;
        var finding = Assert.Single(verdict.Findings);
        Assert.Equal(approved ? RuleSeverity.Should : RuleSeverity.Must, finding.Severity);
        Assert.Equal(canonical, finding.Rule);
        Assert.Equal(approved, verdict.Approved);
    }

    [Fact]
    public void An_unknown_rule_id_does_not_ground_a_must_but_is_kept_as_written()
    {
        var verdict = Parse(WithFinding("{\"severity\":\"Must\",\"rule\":\"Server/Other\",\"problem\":\"p\"}"));

        var finding = Assert.Single(verdict.Findings);
        Assert.Equal(RuleSeverity.Should, finding.Severity);
        Assert.Equal("Server/Other", finding.Rule);
        Assert.True(verdict.Approved);
    }

    [Theory]
    [InlineData("regression", """{"trigger":"Save an edited order","failure":"Reload shows the old total instead of the saved total"}""", false)]
    [InlineData("regression", "null", true)]
    [InlineData("regression", """{"trigger":"Save an edited order","failure":" "}""", true)]
    [InlineData("regression", """{"failure":"Reload shows the old total"}""", true)]
    [InlineData("late", """{"trigger":"Save an edited order","failure":"Reload shows the old total"}""", true)]
    public void A_first_review_regression_requires_a_trigger_and_a_failure(string origin, string scenario, bool approved)
    {
        var verdict = Parse(WithFinding(
            $$"""{"severity":"must","problem":"The edit is lost","origin":"{{origin}}","regression":{{scenario}} }"""));

        Assert.Equal(approved ? RuleSeverity.Should : RuleSeverity.Must, Assert.Single(verdict.Findings).Severity);
        Assert.Equal(approved, verdict.Approved);
    }

    [Fact]
    public void Only_should_findings_approve()
    {
        var verdict = Parse(
            "{\"summary\":\"s\",\"findings\":[{\"severity\":\"should\",\"problem\":\"a\"},{\"severity\":\"SHOULD\",\"problem\":\"b\"}]}");

        Assert.Equal(2, verdict.Findings.Count);
        Assert.All(verdict.Findings, f => Assert.Equal(RuleSeverity.Should, f.Severity));
        Assert.True(verdict.Approved);
    }

    [Fact]
    public void Missing_optional_members_are_tolerated()
    {
        var verdict = Parse("{\"findings\":[{\"severity\":\"should\",\"problem\":\"p\",\"extra\":{\"x\":1}}],\"mood\":\"ok\"}");

        Assert.Equal("", verdict.Summary);
        Assert.Equal(new ReviewFinding(RuleSeverity.Should, null, null, null, "p", null), Assert.Single(verdict.Findings));
    }

    [Fact]
    public void Members_of_the_wrong_type_are_stored_as_none()
    {
        var verdict = Parse(WithFinding("{\"severity\":\"should\",\"problem\":\"p\",\"rule\":7,\"file\":[\"a\"],\"fix\":false}"));

        Assert.Equal(new ReviewFinding(RuleSeverity.Should, null, null, null, "p", null), Assert.Single(verdict.Findings));
    }

    [Theory]
    [InlineData("42", 42)]
    [InlineData("\"42\"", 42)]
    [InlineData("\"42-50\"", null)]
    [InlineData("4.5", null)]
    [InlineData("null", null)]
    public void Line_is_a_whole_number_or_nothing(string json, int? expected)
    {
        var verdict = Parse(WithFinding($"{{\"severity\":\"should\",\"problem\":\"p\",\"line\":{json}}}"));

        Assert.Equal(expected, Assert.Single(verdict.Findings).Line);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Looks good to me.")]
    [InlineData("{\"summary\":\"s\"}")]
    [InlineData("{\"findings\":{}}")]
    [InlineData("{\"findings\":[{\"severity\":\"must\"}]}")]
    [InlineData("{\"findings\":[{\"severity\":\"must\",\"problem\":\"  \"}]}")]
    [InlineData("{\"findings\":[{\"severity\":\"blocker\",\"problem\":\"p\"}]}")]
    [InlineData("{\"findings\":[{\"problem\":\"p\"}]}")]
    [InlineData("{\"findings\":[\"p\"]}")]
    [InlineData("[{\"findings\":[]}]")]
    [InlineData("{\"summary\":\"s\",\"findings\":[]}\nThat is all.")]
    [InlineData("{\"summary\":\"s\",\"findings\":[]}\n```\n```")]
    public void Unreadable_text_gives_no_verdict(string? text)
    {
        Assert.Null(ReviewVerdict.Parse(text, Given));
    }

    [Fact]
    public void A_finding_may_name_a_criterion()
    {
        static ReviewFinding One(string member) => Assert.Single(Parse(
            "{\"summary\":\"s\",\"findings\":[{\"severity\":\"should\"," + member + "\"problem\":\"p\"}]}").Findings);

        Assert.Equal("AC2", One("\"criterion\":\"AC2\",").Criterion);
        Assert.Equal("AC99", One("\"criterion\":\"AC99\",").Criterion);
        Assert.Null(One("").Criterion);
        Assert.Null(One("\"criterion\":null,").Criterion);
        Assert.Null(One("\"criterion\":2,").Criterion);
    }
}
