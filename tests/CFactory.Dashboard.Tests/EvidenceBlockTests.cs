using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard.Components;

namespace CFactory.Dashboard.Tests;

public class EvidenceBlockTests : BunitContext
{
    private static EvidenceDto Evidence() => new(
    [
        new EvidenceCriterionDto("AC1", "Does a thing", "test", "met", "covered",
            [new EvidenceEntryDto("tests/ThingTests.cs", 42, "Does_a_thing"), new EvidenceEntryDto("src/Thing.cs", null, "")]),
        new EvidenceCriterionDto("AC2", "Does another", "review", "not met", "missing", []),
        new EvidenceCriterionDto("AC3", "Docs", "manual", "manual", "", []),
    ],
    [
        new VerifyResultDto("build", true, 0, 65000),
        new VerifyResultDto("test", false, 1, 3000),
    ]);

    [Fact]
    public void Renders_a_row_per_criterion_with_evidence_as_file_line_and_note()
    {
        var cut = Render<EvidenceBlock>(p => p.Add(c => c.Evidence, Evidence()));

        Assert.Contains("Evidence", cut.Find("h2").TextContent);
        var rows = cut.FindAll(".evidence-criteria tbody tr");
        Assert.Equal(3, rows.Count);
        var cells = rows[0].QuerySelectorAll("td").Select(c => c.TextContent).ToArray();
        Assert.Equal("AC1", cells[0]);
        Assert.Equal("Does a thing", cells[1]);
        Assert.Equal("test", cells[2]);
        Assert.Equal("met", cells[3]);
        Assert.Equal("covered", cells[4]);
        Assert.Contains("tests/ThingTests.cs:42", cells[5]);
        Assert.Contains("Does_a_thing", cells[5]);
        Assert.Contains("src/Thing.cs", cells[5]);
        Assert.DoesNotContain("src/Thing.cs:", cells[5]);
    }

    [Fact]
    public void Not_met_rows_have_their_own_class()
    {
        var cut = Render<EvidenceBlock>(p => p.Add(c => c.Evidence, Evidence()));

        var notMet = cut.FindAll("tr.evidence-not-met");
        Assert.Single(notMet);
        Assert.Contains("AC2", notMet[0].TextContent);
    }

    [Fact]
    public void Renders_a_line_per_verify_command()
    {
        var cut = Render<EvidenceBlock>(p => p.Add(c => c.Evidence, Evidence()));

        var lines = cut.FindAll(".evidence-verify li").Select(l => l.TextContent.Trim()).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.Contains("build", lines[0]);
        Assert.Contains("passed", lines[0]);
        Assert.Contains("1:05", lines[0]);
        Assert.Contains("test", lines[1]);
        Assert.Contains("failed", lines[1]);
        Assert.Contains("0:03", lines[1]);
    }
}
