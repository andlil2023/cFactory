using CFactory.Core;

namespace CFactory.Core.Tests;

public class InvestigationResultTests
{
    private const string Full = """
        {
          "summary": "One paragraph on what the PBI asks for and where it lands.",
          "criteria": [
            {
              "id": "AC1",
              "text": "Orders older than 90 days are not returned by ListOrders.",
              "source": "Old orders should not show up.",
              "check": "test",
              "how": "Unit test on OrderQuery with orders on both sides of the limit."
            }
          ],
          "gaps": [
            {
              "severity": "note",
              "criterion": "AC1",
              "problem": "The PBI does not say how old 'old' is.",
              "assumption": "90 days, the retention period already used in OrderArchive."
            }
          ],
          "areas": [
            { "path": "src/Orders/OrderQuery.cs", "why": "Holds the ListOrders filter." }
          ]
        }
        """;

    private static InvestigationResult Parse(string text, bool hasVerifyCommands = true) =>
        InvestigationResult.Parse(text, hasVerifyCommands) ?? throw new Xunit.Sdk.XunitException($"No result from: {text}");

    private static string Doc(string criteria, string gaps = "[]") =>
        $"{{\"criteria\":{criteria},\"gaps\":{gaps}}}";

    private static string Crit(string idMember, string check = "review") =>
        $"{{{idMember}\"text\":\"t\",\"check\":\"{check}\"}}";

    [Fact]
    public void The_example_of_the_spec_parses()
    {
        var result = Parse(Full);

        Assert.Equal("One paragraph on what the PBI asks for and where it lands.", result.Summary);
        var criterion = Assert.Single(result.Criteria);
        Assert.Equal("AC1", criterion.Id);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        Assert.Equal("Old orders should not show up.", criterion.Source);
        var gap = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Note, gap.Severity);
        Assert.Equal("AC1", gap.Criterion);
        Assert.Equal("90 days, the retention period already used in OrderArchive.", gap.Assumption);
        Assert.Equal(new ExpectedArea("src/Orders/OrderQuery.cs", "Holds the ListOrders filter."), Assert.Single(result.Areas));
        Assert.False(result.NeedsClarification);
    }

    [Fact]
    public void A_lead_in_that_quotes_a_json_object_and_a_code_fence_are_tolerated()
    {
        var result = Parse("The PBI said {\"criteria\":[]} somewhere.\n```json\n" + Full + "\n```");

        Assert.Equal(Parse(Full).Criteria, result.Criteria);
        Assert.Equal(Parse(Full).Gaps, result.Gaps);
        Assert.Equal(Parse(Full).Summary, result.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("no json here")]
    [InlineData("{\"criteria\":[]}\nThanks")]
    [InlineData("{\"gaps\":[]}")]
    [InlineData("{\"criteria\":{},\"gaps\":[]}")]
    [InlineData("{\"criteria\":[],\"gaps\":{}}")]
    [InlineData("{\"criteria\":[],\"summary\":\"s\"}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"check\":\"review\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"text\":\"  \",\"check\":\"review\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"automatic\"}],\"gaps\":[]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"blocking\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"must\",\"problem\":\"p\",\"assumption\":\"a\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"note\",\"problem\":\"p\"}]}")]
    [InlineData("{\"criteria\":[],\"gaps\":[{\"severity\":\"note\",\"problem\":\"p\",\"assumption\":\"  \"}]}")]
    public void Unreadable_forms_give_null(string text)
    {
        Assert.Null(InvestigationResult.Parse(text, true));
    }

    [Fact]
    public void Missing_optional_members_are_tolerated()
    {
        var result = Parse(
            "{\"criteria\":[{\"id\":\"AC1\",\"text\":\"t\",\"check\":\"TEST\",\"extra\":1}]," +
            "\"gaps\":[{\"severity\":\"Blocking\",\"problem\":\"p\",\"other\":true}],\"unknown\":{}}");

        Assert.Equal("", result.Summary);
        var criterion = Assert.Single(result.Criteria);
        Assert.Null(criterion.Source);
        Assert.Null(criterion.How);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        Assert.Empty(result.Areas);
        Assert.Equal(GapSeverity.Blocking, Assert.Single(result.Gaps).Severity);

        var area = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]").Replace("]}", "],\"areas\":[{\"path\":\"a.cs\"}]}"));
        Assert.Equal(new ExpectedArea("a.cs", null), Assert.Single(area.Areas));
    }

    [Fact]
    public void A_criterion_without_source_is_a_derived_criterion()
    {
        var nullSource = Parse(Doc("[{\"id\":\"AC1\",\"text\":\"t\",\"source\":null,\"check\":\"review\"}]"));
        var noSource = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]"));

        Assert.Null(Assert.Single(nullSource.Criteria).Source);
        Assert.Null(Assert.Single(noSource.Criteria).Source);
    }

    [Fact]
    public void A_blocking_gap_needs_no_assumption()
    {
        var result = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]", "[{\"severity\":\"blocking\",\"problem\":\"p\"}]"));

        Assert.True(result.NeedsClarification);
        Assert.Equal(1, result.BlockingCount);
    }

    [Fact]
    public void An_empty_criteria_list_gets_a_blocking_gap_from_the_factory()
    {
        var result = Parse(Doc("[]"));

        var gap = Assert.Single(result.Gaps);
        Assert.Equal(GapSeverity.Blocking, gap.Severity);
        Assert.Null(gap.Criterion);
        Assert.Equal("No acceptance criteria could be found or derived.", gap.Problem);
        Assert.True(result.NeedsClarification);
    }

    [Fact]
    public void A_test_criterion_without_verify_commands_becomes_review_with_a_note()
    {
        var result = Parse(Full, hasVerifyCommands: false);

        Assert.Equal(CriterionCheck.Review, Assert.Single(result.Criteria).Check);
        Assert.Equal(2, result.Gaps.Count);
        var extra = result.Gaps[1];
        Assert.Equal(GapSeverity.Note, extra.Severity);
        Assert.Equal("AC1", extra.Criterion);
        Assert.Equal("Criterion AC1 was marked test, but the repository has no verify commands.", extra.Problem);
        Assert.Equal("It is judged by review instead.", extra.Assumption);
        Assert.False(result.NeedsClarification);
    }

    [Fact]
    public void Unique_ids_are_kept_as_written()
    {
        var result = Parse(Doc("[" + Crit("\"id\":\"A\",") + "," + Crit("\"id\":\"B\",") + "]",
            "[{\"severity\":\"note\",\"criterion\":\"a\",\"problem\":\"p\",\"assumption\":\"x\"}]"));

        Assert.Equal(["A", "B"], result.Criteria.Select(c => c.Id));
        Assert.Equal("a", Assert.Single(result.Gaps).Criterion);
    }

    [Fact]
    public void Repeated_or_missing_ids_are_renumbered_and_matching_gap_references_follow()
    {
        var first = Parse(Doc("[" + Crit("\"id\":\"X\",") + "," + Crit("\"id\":\"X\",") + "," + Crit("") + "]"));
        Assert.Equal(["AC1", "AC2", "AC3"], first.Criteria.Select(c => c.Id));

        string Note(string criterion) =>
            $"{{\"severity\":\"note\",\"criterion\":\"{criterion}\",\"problem\":\"p\",\"assumption\":\"x\"}}";
        var second = Parse(Doc(
            "[" + Crit("\"id\":\"P\",") + "," + Crit("\"id\":\"Q\",") + "," + Crit("\"id\":\"P\",") + "]",
            "[" + Note("Q") + "," + Note("P") + "," + Note("Z") + "]"));

        Assert.Equal(["AC1", "AC2", "AC3"], second.Criteria.Select(c => c.Id));
        Assert.Equal(["AC2", "P", "Z"], second.Gaps.Select(g => g.Criterion));
    }

    [Fact]
    public void The_specification_carries_the_outcome()
    {
        var clear = Parse(Full).ToSpecification(7);
        Assert.Equal(7, clear.ExecutionId);
        Assert.Equal(SpecificationOutcome.Clear, clear.Outcome);

        var blocked = Parse(Doc("[" + Crit("\"id\":\"AC1\",") + "]", "[{\"severity\":\"blocking\",\"problem\":\"p\"}]"))
            .ToSpecification(7);
        Assert.Equal(SpecificationOutcome.NeedsClarification, blocked.Outcome);
    }
}
