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
    public void Run25_sibling_inspection_still_blocks_only_with_valid_test_evidence()
    {
        const string item = """
            {"severity":"must","criterion":"AC2","problem":"No independent reference",
             "criterionEvidence":{"kind":"test-gap","trigger":"Remove the final JSON reminder","failure":"Both captures still match"},
             "inspection":{"result":"gap-found","inspectedTests":["Initial_request_text_is_independent_of_the_isolated_workspace"],"missing":"Fixed reference"}}
            """;
        ReviewVerdict Read(string json, CriterionCheck check = CriterionCheck.Test) =>
            ReviewVerdict.ParseFirst(WithFinding(json), [], new Dictionary<string, CriterionCheck> { ["AC2"] = check })!;

        var verdict = Read(item);
        Assert.False(verdict.Approved);
        Assert.Equal("Fixed reference", Assert.Single(verdict.Findings).CriterionEvidence!.Inspection!.Missing);
        Assert.True(Read(item, CriterionCheck.Review).Approved);
        Assert.True(Read(item.Replace("Fixed reference", " ")).Approved);
        Assert.True(Read(item.Replace("\"kind\":", "\"inspection\":null,\"kind\":")).Approved);
    }

    [Fact]
    public void A_bare_object_parses()
    {
        var verdict = Parse(
            "{\"summary\":\"s\",\"findings\":[{\"severity\":\"must\",\"rule\":null,\"file\":\"a.cs\",\"line\":3,\"problem\":\"p\",\"fix\":\"f\"}]}");

        Assert.Equal("s", verdict.Summary);
        Assert.Equal(new ReviewFinding(RuleSeverity.Should, null, "a.cs", 3, "p", "f"), Assert.Single(verdict.Findings));
        Assert.True(verdict.Approved);
    }

    [Theory]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"unverified\",\"inspection\":{\"result\":\"gap-found\",\"inspectedTests\":[\"\\uD800\"],\"missing\":\"fee\"}}", false)]
    [InlineData("null", false)]
    [InlineData("42", false)]
    [InlineData("{}", false)]
    [InlineData("\"defect\"", false)]
    [InlineData("{\"kind\":\"unknown\",\"trigger\":\"twice\",\"failure\":\"wrong\"}", false)]
    [InlineData("{\"kind\":\"defect\",\"trigger\":1,\"failure\":\"wrong\"}", false)]
    [InlineData("{\"kind\":\"defect\",\"trigger\":\"twice\",\"failure\":\" \"}", false)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"unverified\"}", false)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"unverified\",\"inspection\":{\"result\":\"gap-found\",\"inspectedTests\":[\"Cancel\",\" \"],\"missing\":\"fee\"}}", false)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"unverified\",\"inspection\":{\"result\":\"no-tests-found\",\"searched\":\" \",\"missing\":\"fee\"}}", false)]
    [InlineData("{\"kind\":\"defect\",\"trigger\":\" \",\"failure\":\"wrong\"}", false)]
    [InlineData("{\"kind\":\"defect\",\"trigger\":\"twice\",\"failure\":\"wrong\"}", true)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"fee unverified\",\"inspection\":{\"result\":\"gap-found\",\"inspectedTests\":[\"Cancel\"],\"missing\":\" \"}}", false)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"fee unverified\",\"inspection\":{\"result\":\"gap-found\",\"inspectedTests\":[\"Cancel\"],\"missing\":\"fee\"}}", true)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"fee unverified\",\"inspection\":{\"result\":\"no-tests-found\",\"searched\":\"tests\",\"missing\":\"fee\"}}", true)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"fee unverified\",\"inspection\":{\"result\":\"gap-found\",\"inspectedTests\":[\"Cancel\",1],\"missing\":\"fee\"}}", false)]
    [InlineData("{\"kind\":\"test-gap\",\"trigger\":\"twice\",\"failure\":\"fee unverified\",\"inspection\":{\"result\":\"covered\",\"missing\":\"fee\"}}", false)]
    public void Criterion_evidence_requires_a_structured_defect_or_inspected_gap(string evidence, bool blocks)
    {
        var verdict = ReviewVerdict.ParseFirst(WithFinding($"{{\"severity\":\"must\",\"criterion\":\"AC1\",\"problem\":\"p\",\"criterionEvidence\":{evidence}}}"), Given, new Dictionary<string, CriterionCheck>(StringComparer.OrdinalIgnoreCase) { ["AC1"] = CriterionCheck.Test })!;
        var finding = Assert.Single(verdict.Findings);
        Assert.Equal(!blocks, verdict.Approved);
        Assert.Equal(blocks, finding.CriterionEvidence is not null);
        Assert.Equal(!blocks, finding.CriterionDemotionReason is not null);
    }

    [Fact]
    public void Unknown_check_kind_does_not_ground_a_gap_and_duplicate_ids_are_safe()
    {
        var text = WithFinding("""{"severity":"must","criterion":"AC1","problem":"gap","criterionEvidence":{"kind":"test-gap","trigger":"save","failure":"unverified","inspection":{"result":"gap-found","inspectedTests":["Save"],"missing":"total"}}}""");
        Assert.True(ReviewVerdict.Parse(text, Given, ["AC1"])!.Approved);
        Assert.True(ReviewVerdict.ParseFirst(text, Given, new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Review })!.Approved);
        Assert.False(ReviewVerdict.ParseFirst(text, Given, new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Test })!.Approved);
        Assert.True(ReviewVerdict.Parse("""{"findings":[]}""", Given, ["AC1", "ac1"])!.Approved);
        var lower = text.Replace("\"AC1\"", "\"ac1\"");
        Assert.False(ReviewVerdict.ParseFirst(lower, Given, new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Test })!.Approved);
        var defect = WithFinding("""{"severity":"must","criterion":"AC1","problem":"p","criterionEvidence":{"kind":"defect","trigger":"save","failure":"lost"}}""");
        Assert.True(ReviewVerdict.ParseFirst(defect, Given, new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Manual })!.Approved);
    }

    [Fact]
    public void Supplied_rule_preserves_regression_reproduction()
    {
        var verdict = Parse(WithFinding("""{"severity":"must","rule":"server/grpc","problem":"Saved total is wrong","origin":"regression","regression":{"trigger":"Save and reload an edited order","failure":"The old total reloads"}}"""));
        var finding = Assert.Single(verdict.Findings);
        Assert.Equal(RuleSeverity.Must, finding.Severity);
        Assert.Equal("rule", finding.Grounding);
        Assert.Contains("Save and reload an edited order", finding.Problem);
        Assert.Contains("The old total reloads", finding.Problem);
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
    [InlineData("must", "NAMING", "naming", true)]
    [InlineData("should", "SERVER/grpc", "server/grpc", false)]
    public void A_supplied_rule_wins_even_with_a_scoped_criterion_or_late_label(
        string severity, string cited, string canonical, bool approved)
    {
        var verdict = ReviewVerdict.Parse(WithFinding(
            $$"""{"severity":"{{severity}}","rule":"{{cited}}","criterion":"AC1","criterionEvidence":{"kind":"defect","trigger":"save","failure":"value lost"},"origin":"late","problem":"p"}"""),
            Given, criteria: ["AC1"])!;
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
