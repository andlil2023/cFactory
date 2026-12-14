namespace CFactory.PlainTextGate.Tests;

// A block is a sequence the implementer needs to see together, in this order.
// Expected evidence is specified by the fixture, never inferred from the candidate's output.
internal sealed record Transcript(string Id, string[] Lines, params string[][] RequiredBlocks);

internal static class PlainTextTranscripts
{
    internal const string CapacityBoundary = "distinct-errors-at-capacity";
    internal const string RepeatedComparison = "repeated-split-comparison";

    internal static IEnumerable<Transcript> All()
    {
        const string compiler = "Widget.cs(12): error CS1234: missing widget";
        const string fatal = "widget.cpp(12): fatal error C1083: Cannot open include file: 'widget.h'";
        const string manifest = "Widget SDK could not locate its manifest.";
        const string vcs = "error obtaining VCS status: exit status 128";
        const string negative = "error validating junit report: no test cases passed";
        var tail = Enumerable.Range(1, 8).Select(i => $"progress {i}").ToArray();
        static string[] Status(int count, string verb = "handling", string suffix = "") =>
            [.. Enumerable.Range(1, count).Select(i => $"Error {verb} case {i} passed{suffix}")];

        yield return new("compiler-before-status", [compiler, "Build FAILED.", .. Status(100)], [compiler]);
        yield return new("fatal-compiler-after-status", [.. Status(100), fatal, "Build FAILED."], [fatal], ["Build FAILED."]);
        yield return new("unclassified-tail", [.. Status(150), manifest, "stopping"], [manifest]);

        var assertions = Enumerable.Range(1, 17).Select(i => new[]
            { $"Failed Example.Case{i} [3 ms]", "Expected:", $"indigo-{i}", "Actual:", $"vermilion-{i}" }).ToArray();
        yield return new("assertion-blocks-and-compiler",
            [.. assertions.SelectMany(g => g.Append("matched expected result")), compiler], [.. assertions, new[] { compiler }]);

        var names = Enumerable.Range(1, 21).Select(i => $"Failed Example.Case{i} [3 ms]").ToArray();
        var messages = Enumerable.Range(1, 21).Select(i => $"Expected balance to be 42, but found {i}.").ToArray();
        yield return new("assertion-messages-among-stacks", [.. Enumerable.Range(0, 21).SelectMany(i => new[]
            { names[i], "Error Message:", messages[i], "Stack Trace:", "  at Example.Helper()", $"  at Example.Case{i + 1}()" })],
            [.. names.Concat(messages).Select(s => new[] { s })]);

        foreach (var (id, cause) in new[] { ("vcs", vcs), ("negative-summary", "error validating junit report: no tests passed") })
            yield return new(id + "-and-tail", [cause, .. Status(92), .. tail], [cause], tail);

        var timed = Status(92, suffix: " (3 ms)");
        yield return new("negative-before-timed-status", [negative, .. timed, .. tail], [negative], tail);
        yield return new("negative-after-timed-status", [.. timed, negative, .. tail], [negative], tail);

        string[] causes = [vcs, "error obtaining VCS status: exit status 127", negative];
        foreach (var verb in new[] { "handling", "recovery" })
            yield return new(verb + "-flood", [.. causes, .. Status(150, verb), .. tail], causes, tail);

        var inventory = Enumerable.Range(1, 64).Select(i => $"error reading inventory: missing item {i}.").ToArray();
        var full = Enumerable.Range(1, 91).Select(i => $"error reading inventory: absent key {i}.")
            .Concat(Enumerable.Range(1, 9).Select(i => $"error missing required item {i}.")).ToArray();
        yield return new(CapacityBoundary, ["Error recovery case 1 passed", .. full], full);

        string[] distinct = ["Expected:", "red", "Actual:", "blue"], repeated = ["Expected:", "1", "Actual:", "2"];
        yield return new(RepeatedComparison, [.. distinct, .. Enumerable.Range(1, 25).SelectMany(_ => repeated)], distinct, repeated);

        yield return new("numbered-inventory", [.. inventory, .. Enumerable.Range(1, 150).Select(i => $"Error monitor heartbeat {i}")], inventory);
    }
}
