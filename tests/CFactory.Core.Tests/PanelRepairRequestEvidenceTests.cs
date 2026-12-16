using System.Text.Json;

namespace CFactory.Core.Tests;

public class PanelRepairRequestEvidenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Criterion_reference_preserves_trailing_space(bool includeShortId)
    {
        var criteria = new List<CriterionResult> { new("AC2 ", false, "selected", [new("proof.cs", null, "full proof")]) };
        if (includeShortId) criteria.Add(new("AC2", true, "different", []));
        var review = new Review(1, 1, false, "summary", [], [], Criteria: criteria)
            { Id = 42, Reviewer = "acceptance", Round = 2 };
        var prompt = PanelRepairRequestEvidence.Render(new([], ["42:criterion:AC2 "]), [review], 2);
        using var json = JsonDocument.Parse(prompt[prompt.IndexOf('{')..]);
        var criterion = Assert.Single(json.RootElement.GetProperty("CriterionContext").EnumerateArray()).GetProperty("Criterion");
        Assert.Equal("AC2 ", criterion.GetProperty("Id").GetString());
        Assert.False(criterion.GetProperty("Met").GetBoolean());
        Assert.Equal("full proof", criterion.GetProperty("Evidence")[0].GetProperty("Note").GetString());
    }

    [Fact]
    public void Projection_uses_original_indices_and_separates_criterion_context()
    {
        var review = new Review(1, 1, false, "summary", [],
            [new(RuleSeverity.Should, null, "advice.cs", 1, "advice", null),
             new(RuleSeverity.Must, null, "source.cs", 7, "problem", "fix\nproof tail")],
            Criteria: [new("AC1", false, "reason", [new("test.cs", null, "note")])])
            { Id = 42, Reviewer = "quality", Round = 2 };
        var prompt = PanelRepairRequestEvidence.Render(new(["42:1"], ["42:criterion:AC1"]), [review], 2);
        using var json = JsonDocument.Parse(prompt[(prompt.IndexOf('{'))..]);
        var root = json.RootElement;
        var finding = Assert.Single(root.GetProperty("AssignedFindings").EnumerateArray());
        Assert.Equal("42:1", finding.GetProperty("Reference").GetString());
        Assert.Equal("quality", finding.GetProperty("Reviewer").GetString());
        Assert.Equal("fix\nproof tail", finding.GetProperty("Finding").GetProperty("Fix").GetString());
        var criterion = Assert.Single(root.GetProperty("CriterionContext").EnumerateArray());
        Assert.Equal("42:criterion:AC1", criterion.GetProperty("Reference").GetString());
        Assert.Equal("note", criterion.GetProperty("Criterion").GetProperty("Evidence")[0].GetProperty("Note").GetString());
        Assert.DoesNotContain("advice.cs", prompt);
    }
}
