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

    private static string Evidence(int task, int attempt, int trimmedOneHop = 0, int trimmedUnmappable = 0, int? unmappableListsRun = null) =>
        JsonSerializer.Serialize(new
        {
            task, attempt, command = "unit", resultRows = 0, results = Array.Empty<string>(),
            ran = new { direct = 1, oneHop = 0, unmappable = 0 },
            trimmed = new { direct = 0, oneHop = trimmedOneHop, unmappable = trimmedUnmappable },
            unmappableListsRun, skipped = 0
        }, new JsonSerializerOptions(Json) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });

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

    [Fact]
    public void An_unmappable_list_that_ran_is_selected_even_when_a_later_list_was_trimmed()
    {
        var report = FinalRunMisses.Classify(["N.Ran", "N.Cut"],
            [Selection(1, 1, [], [], [["N.Ran"], ["N.Cut"]])],
            [Evidence(1, 1, trimmedUnmappable: 1, unmappableListsRun: 1)]);

        Assert.Equal(["N.Ran"], report.Selected);
        Assert.Equal(["N.Cut"], report.Trimmed);
    }

    [Fact]
    public void Events_without_unmappableListsRun_keep_the_per_tier_rule()
    {
        var report = FinalRunMisses.Classify(["N.Ran", "N.Cut"],
            [Selection(1, 1, [], [], [["N.Ran"], ["N.Cut"]])],
            [Evidence(1, 1, trimmedUnmappable: 1)]);

        Assert.Empty(report.Selected);
        Assert.Equal(["N.Cut", "N.Ran"], report.Trimmed.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Read_normalises_null_lists_to_empty()
    {
        var report = FinalRunMisses.Read("""{"selected":null,"unselected":["N.A"]}""")!;

        Assert.Empty(report.Selected);
        Assert.Empty(report.Trimmed);
        Assert.Equal(["N.A"], report.Unselected);
    }

    [Fact]
    public async Task A_store_failure_while_recording_misses_is_swallowed_and_noted()
    {
        var inner = new InMemoryRunStore();
        var store = new FlakyRunStore(inner);
        var run = await inner.AddRunAsync("text", "fixture", PbiSnapshot.Create("PBI"), "repo", Path.GetTempPath());
        var execution = await inner.AddExecutionAsync(run.Id, "final-verification", "factory", "");
        store.FailAppendOutputTimes(1);

        await FinalVerificationGate.TryRecordMissesAsync(store, run.Id, execution.Id, ["  Failed N.A [1 ms]"], _ => Task.CompletedTask);

        var output = Assert.Single(await inner.ListOutputAsync(execution.Id));
        Assert.Equal("system", output.Kind);
        Assert.StartsWith("test-impact: miss tracking failed: ", output.Text);
    }
}
