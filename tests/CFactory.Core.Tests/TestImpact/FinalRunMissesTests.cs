using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class FinalRunMissesTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    // Same shapes TestImpactCheck writes.
    private static string Selection(int task, int attempt, string[] direct, string[] oneHop, string[][]? unmappable = null) =>
        JsonSerializer.Serialize(new
        {
            task, attempt, command = "unit", direct, oneHop, unmappable = unmappable ?? [], leftToFinalRun = Array.Empty<string>(),
            changedMembers = 1, selectionSeconds = 0.1
        }, Json);

    private static string Evidence(int task, int attempt, int trimmedOneHop = 0, int trimmedUnmappable = 0) =>
        JsonSerializer.Serialize(new
        {
            task, attempt, command = "unit", resultRows = 0, results = Array.Empty<string>(),
            ran = new { direct = 1, oneHop = 0, unmappable = 0 },
            trimmed = new { direct = 0, oneHop = trimmedOneHop, unmappable = trimmedUnmappable }, skipped = 0
        }, Json);

    [Fact]
    public void Parses_failed_test_names_and_strips_theory_arguments()
    {
        string[] lines = ["  Failed N.T.B(x: 1) [3 ms]", "  Failed N.T.A [12 ms]", "  Failed N.T.A [1 ms]", "  Error Message:"];

        Assert.Equal(["N.T.A", "N.T.B"], FinalRunMisses.FailedTests(lines));
    }

    [Fact]
    public void Ignores_summary_lines()
    {
        Assert.Empty(FinalRunMisses.FailedTests(["Failed!  - Failed: 2, Passed: 5, Skipped: 0, Total: 7", "Passed!  - Failed: 0"]));
    }

    [Fact]
    public void Classifies_selected_trimmed_and_unselected()
    {
        var report = FinalRunMisses.Classify(
            ["N.A", "N.B", "N.C", "N.D"],
            [Selection(1, 1, ["N.A"], ["N.B"]), Selection(2, 1, [], ["N.D"], [["N.U"]])],
            [Evidence(1, 1, trimmedOneHop: 1), Evidence(2, 1)]);

        Assert.Equal(["N.A", "N.D"], report.Selected);
        Assert.Equal(["N.B"], report.Trimmed);
        Assert.Equal(["N.C"], report.Unselected);
    }

    [Fact]
    public void A_test_trimmed_in_one_check_but_run_in_another_counts_as_selected()
    {
        var report = FinalRunMisses.Classify(["N.A"],
            [Selection(1, 1, [], ["N.A"]), Selection(1, 2, [], ["N.A"])],
            [Evidence(1, 1, trimmedOneHop: 1), Evidence(1, 2)]);

        Assert.Equal(["N.A"], report.Selected);
    }

    [Fact]
    public void Trimmed_count_applies_to_the_tier_the_test_was_listed_in()
    {
        var report = FinalRunMisses.Classify(["N.A", "N.U"],
            [Selection(1, 1, ["N.A"], [], [["N.U"]])],
            [Evidence(1, 1, trimmedUnmappable: 2)]);

        Assert.Equal(["N.A"], report.Selected);
        Assert.Equal(["N.U"], report.Trimmed);
    }

    [Fact]
    public void Missing_evidence_or_malformed_events_never_count_as_trimmed()
    {
        var report = FinalRunMisses.Classify(["N.A"], ["not json", Selection(1, 1, [], ["N.A"])], ["{}"]);

        Assert.Equal(["N.A"], report.Selected);
    }
}
