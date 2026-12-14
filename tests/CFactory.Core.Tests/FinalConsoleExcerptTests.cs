using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class FinalConsoleExcerptTests
{
    [Fact]
    public void Fitting_transcript_is_verbatim_including_repeated_and_blank_lines()
    {
        string[] lines = [" Actual: ", "   ", " x ", "", " x "];
        Assert.Equal(string.Join('\n', lines), FinalConsoleExcerpt.Select(lines));
    }

    [Fact]
    public void Character_pressure_drops_whole_context_lines_not_assertion_values()
    {
        string[] assertion = ["Failed Inventory.Name [2 ms]", "Error Message:", "Assert.Equal() Failure", "Expected:", new string('a', 1999) + "x", "Actual:", new string('a', 1999) + "y"];
        var noise = Enumerable.Range(1, 25).Select(n => $"{n:D2}" + new string('.', 1998));
        string[] lines = [.. assertion, .. noise];
        var excerpt = FinalConsoleExcerpt.Select(lines);
        Assert.InRange(excerpt.Length, 1, 30_000);
        Assert.Contains(string.Join('\n', assertion), excerpt);
        Assert.All(excerpt.Split('\n'), row => Assert.Contains(row, lines));
    }

    [Fact]
    public void Repeated_cause_does_not_evict_a_distinct_cause_or_its_terminal_context()
    {
        const string vcs = "error obtaining VCS status: exit status 128";
        var inventory = Enumerable.Range(1, 91).Select(i => $"error reading inventory: absent key {i}.").ToArray();
        var terminal = Enumerable.Range(2, 8).Select(i => $"Error recovery case {i} passed").ToArray();
        var excerpt = FinalConsoleExcerpt.Select(["Error recovery case 1 passed", vcs, .. inventory, vcs, .. terminal]);
        Assert.Equal(new[] { vcs }.Concat(inventory).Concat(terminal), excerpt.Split('\n'));
    }

    [Fact]
    public void Uncoded_error_among_numbered_bare_error_records_survives_in_either_order()
    {
        const string cause = "error cannot read catalog";
        var noise = Enumerable.Range(1, 150).Select(i => $"Error monitor heartbeat {i}").ToArray();
        Assert.Contains(cause, FinalConsoleExcerpt.Select([cause, .. noise]).Split('\n'));
        Assert.Contains(cause, FinalConsoleExcerpt.Select([.. noise, cause]).Split('\n'));
    }

    [Fact]
    public void Final_value_is_part_of_verbatim_block_identity()
    {
        string[] distinct = ["Expected:", "1", "Actual:", " 2"], repeated = ["Expected:", "1", "Actual:", "2"];
        var excerpt = FinalConsoleExcerpt.Select([.. distinct, .. Enumerable.Range(1, 25).SelectMany(_ => repeated)]);
        Assert.Equal(distinct.Concat(Enumerable.Range(1, 24).SelectMany(_ => repeated)), excerpt.Split('\n'));
    }

    [Fact]
    public void Many_comparisons_fit_as_whole_pairs_not_one_oversized_block()
    {
        var lines = Enumerable.Range(1, 110).SelectMany(i => new[] { $"Expected: {i}", $"Actual: {i + 1}" }).ToArray();
        Assert.Equal(lines.TakeLast(100), FinalConsoleExcerpt.Select(lines).Split('\n'));
    }
}
