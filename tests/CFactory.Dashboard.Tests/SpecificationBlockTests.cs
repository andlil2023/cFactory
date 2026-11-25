using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard.Components;

namespace CFactory.Dashboard.Tests;

public class SpecificationBlockTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static SpecificationDto Spec(string outcome = "clear", bool hasProposal = false,
        CriterionDto[]? criteria = null, GapDto[]? gaps = null, AreaDto[]? areas = null, string summary = "Summary text.") =>
        new(11, outcome, summary, criteria ?? [], gaps ?? [], areas ?? [], T0, hasProposal);

    private static CriterionDto Criterion(string id = "AC1", string text = "Orders can be listed", string? source = "List orders",
        string check = "test", string? how = "A list test") => new(id, text, source, check, how);

    private IRenderedComponent<SpecificationBlock> RenderBlock(SpecificationDto spec, long runId = 7, string state = "NeedsClarification", bool expand = true)
    {
        var cut = Render<SpecificationBlock>(p => p.Add(c => c.Specification, spec).Add(c => c.RunId, runId).Add(c => c.State, state));
        if (expand && cut.Find("button.output-toggle").GetAttribute("aria-expanded") != "true")
            cut.Find("button.output-toggle").Click();
        return cut;
    }

    [Fact]
    public void The_block_is_collapsed_by_default_and_toggles()
    {
        var cut = RenderBlock(Spec(criteria: [Criterion()], gaps: [new GapDto("note", null, "p", null, false)],
            areas: [new AreaDto("src", "why")]), expand: false);

        var toggle = cut.Find("section[data-section=\"specification\"] h2 button");
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        Assert.Contains("Specification", cut.Find("h2").TextContent);
        Assert.Empty(cut.FindAll(".spec-head, .spec-criteria, .spec-gaps, .spec-areas, .spec-manual, .spec-hints"));

        toggle.Click();
        Assert.Equal("true", cut.Find("h2 button").GetAttribute("aria-expanded"));
        Assert.NotEmpty(cut.FindAll(".spec-head"));
        Assert.NotEmpty(cut.FindAll(".spec-criteria"));
        Assert.NotEmpty(cut.FindAll(".spec-gaps"));
        Assert.NotEmpty(cut.FindAll(".spec-areas"));

        cut.Find("h2 button").Click();
        Assert.Equal("false", cut.Find("h2 button").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".spec-head, .spec-criteria"));
    }

    [Fact]
    public void A_clear_specification_shows_criteria_gaps_and_areas()
    {
        var cut = RenderBlock(Spec(
            criteria: [Criterion()],
            gaps: [new GapDto("note", "AC1", "Paging unclear", "Page size 50", false)],
            areas: [new AreaDto("src/Orders", "Holds the list code")]));

        Assert.Equal("Specification", cut.Find("section[data-section=\"specification\"] h2 .output-title").TextContent);
        Assert.Contains("clear", cut.Find(".spec-outcome").TextContent);
        Assert.Contains("Summary text.", cut.Find(".spec-summary").TextContent);
        Assert.Equal(["Id", "Criterion", "PBI wording", "Check", "How"], cut.FindAll("table.spec-criteria th").Select(h => h.TextContent));
        Assert.Equal(["AC1", "Orders can be listed", "List orders", "test", "A list test"],
            cut.FindAll("table.spec-criteria tbody td").Select(c => c.TextContent.Trim()));
        Assert.Equal(["Severity", "Criterion", "Problem", "Assumption"], cut.FindAll("table.spec-gaps th").Select(h => h.TextContent));
        Assert.Equal(["note", "AC1", "Paging unclear", "Page size 50"],
            cut.FindAll("table.spec-gaps tbody td").Select(c => c.TextContent.Trim()));
        var area = cut.Find(".spec-areas li");
        Assert.Contains("src/Orders", area.TextContent);
        Assert.Contains("Holds the list code", area.TextContent);
        Assert.Empty(cut.FindAll(".spec-hints"));
    }

    [Fact]
    public void A_needs_clarification_specification_leads_with_the_blocking_gaps_and_both_hints()
    {
        var cut = RenderBlock(Spec("needs-clarification", hasProposal: true,
            criteria: [Criterion()],
            gaps:
            [
                new GapDto("note", null, "A note", null, false),
                new GapDto("blocking", "AC1", "Which status counts?", null, false),
            ]), runId: 7);

        Assert.Contains("needs-clarification", cut.Find(".spec-outcome").TextContent);
        var blocking = cut.Find(".spec-blocking");
        Assert.Contains("Which status counts?", blocking.TextContent);
        Assert.DoesNotContain("A note", blocking.TextContent);
        Assert.Equal(["cfactory proceed 7", "/factory-update-pbi 7"], cut.FindAll(".spec-hints code").Select(c => c.TextContent));

        // blocking gaps come before the criteria table
        var markup = cut.Markup;
        Assert.True(markup.IndexOf("spec-blocking", StringComparison.Ordinal) < markup.IndexOf("spec-criteria", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_a_proposal_the_update_hint_is_left_out()
    {
        var cut = RenderBlock(Spec("needs-clarification", hasProposal: false, gaps: [new GapDto("blocking", null, "p", null, false)]));

        Assert.Equal(["cfactory proceed 7"], cut.FindAll(".spec-hints code").Select(c => c.TextContent));
    }

    [Fact]
    public void A_stopped_run_with_blocking_gaps_has_no_proceed_hint()
    {
        var spec = Spec("needs-clarification", gaps: [new GapDto("blocking", "AC1", "Which status counts?", null, false)]);

        var stopped = RenderBlock(spec, state: "Stopped");
        Assert.Contains("Which status counts?", stopped.Find(".spec-blocking").TextContent);
        Assert.DoesNotContain("cfactory proceed", stopped.Markup);
        Assert.Empty(stopped.FindAll(".spec-hints"));

        var withProposal = RenderBlock(spec with { HasProposal = true }, state: "Stopped");
        Assert.Equal(["/factory-update-pbi 7"], withProposal.FindAll(".spec-hints code").Select(c => c.TextContent));
    }

    [Fact]
    public void A_specification_that_is_not_blocking_hints_at_the_update_only_with_a_proposal()
    {
        var with = RenderBlock(Spec("proceeded", hasProposal: true));
        Assert.Equal(["/factory-update-pbi 7"], with.FindAll(".spec-hints code").Select(c => c.TextContent));

        var without = RenderBlock(Spec("clear", hasProposal: false));
        Assert.Empty(without.FindAll(".spec-hints"));
    }

    [Fact]
    public void Manual_criteria_are_listed_for_the_developer()
    {
        var cut = RenderBlock(Spec(criteria:
        [
            Criterion("AC1", "Automated", check: "test"),
            Criterion("AC2", "Looks right on screen", check: "manual", how: "Open the page"),
        ]));

        var manual = cut.Find(".spec-manual");
        Assert.Contains("For you to check", manual.TextContent);
        Assert.Contains("Looks right on screen", manual.TextContent);
        Assert.DoesNotContain("Automated", manual.TextContent);

        Assert.Empty(RenderBlock(Spec(criteria: [Criterion()])).FindAll(".spec-manual"));
    }

    [Fact]
    public void A_derived_criterion_shows_a_dash_for_the_pbi_wording()
    {
        var cut = RenderBlock(Spec(criteria: [Criterion(source: null, how: null)]));

        Assert.Equal("—", cut.Find("table.spec-criteria tbody td:nth-child(3)").TextContent.Trim());
    }

    [Fact]
    public void An_accepted_gap_is_marked()
    {
        var cut = RenderBlock(Spec(gaps:
        [
            new GapDto("blocking", null, "Open question", "Assume X", true),
            new GapDto("note", null, "Other", null, false),
        ]));

        var rows = cut.FindAll("table.spec-gaps tbody tr");
        Assert.Contains("accepted", rows[0].QuerySelector("td")!.TextContent);
        Assert.DoesNotContain("accepted", rows[1].QuerySelector("td")!.TextContent);
    }

    [Theory]
    [InlineData("needs-clarification", "NeedsClarification")]
    [InlineData("needs-clarification", "Stopped")]
    public void A_specification_that_needs_clarification_starts_open(string outcome, string state)
    {
        var cut = RenderBlock(Spec(outcome, gaps: [new GapDto("blocking", "AC1", "Which status counts?", null, false)]),
            state: state, expand: false);

        Assert.Equal("true", cut.Find("button.output-toggle").GetAttribute("aria-expanded"));
        Assert.Contains("Which status counts?", cut.Find(".spec-body").TextContent);

        cut.Find("button.output-toggle").Click();
        Assert.Empty(cut.FindAll(".spec-body"));
    }

    [Theory]
    [InlineData("clear")]
    [InlineData("proceeded")]
    public void Any_other_specification_starts_collapsed(string outcome)
    {
        var cut = RenderBlock(Spec(outcome), state: "Succeeded", expand: false);

        Assert.Equal("false", cut.Find("button.output-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".spec-body"));
    }

    [Fact]
    public void The_open_body_is_one_box_below_the_header()
    {
        var cut = RenderBlock(Spec(criteria: [Criterion()]));

        var section = cut.Find("section.specification");
        Assert.Equal(["output-header", "spec-body"], section.Children.Select(c => c.ClassName));
        Assert.NotNull(section.QuerySelector(".spec-body table.spec-criteria"));
    }

    [Fact]
    public void Text_from_the_investigator_is_shown_as_text()
    {
        var cut = RenderBlock(Spec(summary: "<i>sum</i>",
            criteria: [Criterion(text: "<b>x</b>")],
            gaps: [new GapDto("note", null, "<u>p</u>", "<em>a</em>", false)],
            areas: [new AreaDto("<s>path</s>", "<mark>why</mark>")]));

        Assert.Contains("&lt;b&gt;x&lt;/b&gt;", cut.Markup);
        Assert.Empty(cut.FindAll("b, i, u, em, s, mark"));
    }
}
