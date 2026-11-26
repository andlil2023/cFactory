using CFactory.Core;

namespace CFactory.Core.Tests;

public class FinalReviewVerdictTests
{
    private static readonly string[] Ids = ["AC1", "AC2"];

    private const string Good = """
        {"approved": true, "summary": "ok",
         "criteria": [{"id":"AC1","met":true,"reason":"done"},{"id":"AC2","met":true,"reason":"also"}],
         "findings": []}
        """;

    private static FinalReviewVerdict? Parse(string text) => FinalReviewVerdict.Parse(text, Ids, []);

    [Fact]
    public void ApprovedIgnoring_skips_dismissed_criteria_case_insensitive()
    {
        var verdict = Parse("""
            {"criteria": [{"id":"AC1","met":true,"reason":""},{"id":"AC2","met":false,"reason":"no"}],
             "findings": []}
            """);
        Assert.NotNull(verdict);
        Assert.False(verdict.Approved);
        Assert.True(verdict.ApprovedIgnoring(new HashSet<string> { "ac2" }));
        Assert.False(verdict.ApprovedIgnoring(new HashSet<string> { "AC1" }));
    }

    [Fact]
    public void A_valid_verdict_is_read_and_approved()
    {
        var verdict = Parse("Some text.\n" + Good);
        Assert.NotNull(verdict);
        Assert.True(verdict.Approved);
        Assert.Equal(["AC1", "AC2"], verdict.Criteria.Select(c => c.Id));
        Assert.Equal("done", verdict.Criteria[0].Reason);
        Assert.Equal("ok", verdict.Summary);
    }

    [Fact]
    public void The_agents_own_approved_does_not_decide()
    {
        var verdict = Parse("""
            {"approved": true, "criteria": [{"id":"AC1","met":true,"reason":""},{"id":"AC2","met":false,"reason":"no"}],
             "findings": []}
            """);
        Assert.NotNull(verdict);
        Assert.False(verdict.Approved);
        Assert.Equal(1, verdict.UnmetCount);
        Assert.Equal(0, verdict.MustCount);
    }

    [Fact]
    public void A_must_finding_rejects_and_a_should_finding_does_not()
    {
        const string head = "{\"criteria\": [{\"id\":\"AC1\",\"met\":true,\"reason\":\"\"},{\"id\":\"AC2\",\"met\":true,\"reason\":\"\"}], \"findings\": ";
        var must = Parse(head + "[{\"severity\":\"must\",\"problem\":\"p\"}]}");
        var should = Parse(head + "[{\"severity\":\"should\",\"problem\":\"p\"}]}");
        Assert.False(must!.Approved);
        Assert.Equal(1, must.MustCount);
        Assert.True(should!.Approved);
    }

    [Fact]
    public void A_rule_given_decides_the_severity_of_a_finding()
    {
        var rule = new Rule("r/one", RuleKind.Review, RuleSeverity.Must, [], [], "text");
        var verdict = FinalReviewVerdict.Parse(
            "{\"criteria\":[],\"findings\":[{\"severity\":\"should\",\"rule\":\"R/ONE\",\"problem\":\"p\"}]}", [], [rule]);
        Assert.NotNull(verdict);
        Assert.Equal(1, verdict.MustCount);
        Assert.Equal("r/one", verdict.Findings[0].Rule);
    }

    [Fact]
    public void A_run_without_criteria_is_approved_on_findings_alone()
    {
        var verdict = FinalReviewVerdict.Parse("{\"findings\": []}", [], []);
        Assert.NotNull(verdict);
        Assert.True(verdict.Approved);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("{\"criteria\": []}")] // no findings
    [InlineData("{\"findings\": []}")] // criteria missing
    [InlineData("{\"criteria\": {}, \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":true,\"reason\":\"\"}], \"findings\": []}")] // AC2 missing
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":true},{\"id\":\"AC2\",\"met\":true},{\"id\":\"AC9\",\"met\":true}], \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":true},{\"id\":\"AC1\",\"met\":true},{\"id\":\"AC2\",\"met\":true}], \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":\"yes\"},{\"id\":\"AC2\",\"met\":true}], \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\"},{\"id\":\"AC2\",\"met\":true}], \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"met\":true},{\"id\":\"AC2\",\"met\":true}], \"findings\": []}")]
    [InlineData("{\"criteria\": [\"AC1\",\"AC2\"], \"findings\": []}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":true},{\"id\":\"AC2\",\"met\":true}], \"findings\": [{\"severity\":\"bad\",\"problem\":\"p\"}]}")]
    [InlineData("{\"criteria\": [{\"id\":\"AC1\",\"met\":true},{\"id\":\"AC2\",\"met\":true}], \"findings\": [{\"severity\":\"must\"}]}")]
    public void An_unreadable_verdict_is_null(string text) => Assert.Null(Parse(text));

    private static string WithEvidence(string evidenceProperty) =>
        "{\"criteria\": [{\"id\":\"AC1\",\"met\":true" + evidenceProperty +
        "},{\"id\":\"AC2\",\"met\":true}], \"findings\": []}";

    [Fact]
    public void Evidence_is_read()
    {
        var verdict = Parse(WithEvidence(
            ",\"evidence\":[{\"file\":\"a/B.cs\",\"line\":12,\"note\":\"T1\"},{\"file\":\"c.cs\",\"line\":null,\"note\":\"n\"},{\"file\":\"d.cs\"}]"));

        Assert.NotNull(verdict);
        Assert.Equal([new CriterionEvidence("a/B.cs", 12, "T1"), new CriterionEvidence("c.cs", null, "n"),
            new CriterionEvidence("d.cs", null, "")], verdict.Criteria[0].Evidence);
        Assert.Empty(verdict.Criteria[1].Evidence);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"evidence\":null")]
    [InlineData(",\"evidence\":[]")]
    public void Missing_null_or_empty_evidence_is_accepted(string property)
    {
        var verdict = Parse(WithEvidence(property));
        Assert.NotNull(verdict);
        Assert.Empty(verdict.Criteria[0].Evidence);
    }

    [Theory]
    [InlineData(",\"evidence\":{}")]
    [InlineData(",\"evidence\":\"x\"")]
    [InlineData(",\"evidence\":[\"a.cs\"]")]
    [InlineData(",\"evidence\":[{\"line\":1,\"note\":\"n\"}]")]
    [InlineData(",\"evidence\":[{\"file\":3,\"note\":\"n\"}]")]
    [InlineData(",\"evidence\":[{\"file\":\"\",\"note\":\"n\"}]")]
    [InlineData(",\"evidence\":[{\"file\":\"a.cs\",\"line\":\"7\"}]")]
    [InlineData(",\"evidence\":[{\"file\":\"a.cs\",\"line\":1.5}]")]
    [InlineData(",\"evidence\":[{\"file\":\"a.cs\",\"note\":5}]")]
    public void Malformed_evidence_makes_the_verdict_unreadable(string property) =>
        Assert.Null(Parse(WithEvidence(property)));

    [Fact]
    public void Text_after_the_object_makes_it_unreadable()
    {
        Assert.Null(Parse(Good + "\nmore words"));
    }
}
