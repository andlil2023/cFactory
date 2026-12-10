using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Failed final-run tests, split by whether task-time selection chose them, trimmed them, or never listed them.</summary>
public sealed record FinalRunMissReport(IReadOnlyList<string> Selected, IReadOnlyList<string> Trimmed, IReadOnlyList<string> Unselected);

public static partial class FinalRunMisses
{
    [GeneratedRegex(@"^\s*Failed\s+(\S+?)(\(.*)?\s+\[", RegexOptions.CultureInvariant)]
    private static partial Regex FailedLine();

    /// <summary>The failed test names in the output of a final verification command: distinct, ordinal order.</summary>
    public static IReadOnlyList<string> FailedTests(IEnumerable<string> finalVerificationOutputLines) =>
        [.. finalVerificationOutputLines.Select(l => FailedLine().Match(l)).Where(m => m.Success)
            .Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    /// <summary>The report of a stored <c>test-impact-misses</c> event, or null when the text is not one.</summary>
    public static FinalRunMissReport? Read(string json)
    {
        try { return JsonSerializer.Deserialize<FinalRunMissReport>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { return null; }
    }

    private readonly record struct CheckKey(int Task, int Attempt, string Command);

    /// <summary>
    /// Pairs each selection event with the evidence event of the same check invocation (same task, attempt and command, in
    /// event order). A test is Trimmed only when every check that listed it reported a non-zero trimmed count for its tier.
    /// </summary>
    public static FinalRunMissReport Classify(IReadOnlyList<string> failedTests,
        IEnumerable<string> selectionEventJson, IEnumerable<string> evidenceEventJson)
    {
        var evidence = new Dictionary<(CheckKey, int), JsonElement>();
        var seen = new Dictionary<CheckKey, int>();
        foreach (var json in evidenceEventJson)
            if (Parse(json) is { } e && Key(e) is { } key)
                evidence[(key, seen[key] = seen.GetValueOrDefault(key) + 1)] = e;

        var listed = new Dictionary<string, bool>(StringComparer.Ordinal); // test -> every listing trimmed it
        seen.Clear();
        foreach (var json in selectionEventJson)
        {
            if (Parse(json) is not { } selection || Key(selection) is not { } key) continue;
            var occurrence = seen[key] = seen.GetValueOrDefault(key) + 1;
            JsonElement? paired = evidence.TryGetValue((key, occurrence), out var found) ? found : null;
            foreach (var (tier, tests) in Tiers(selection))
            {
                var tierTrimmed = Count(paired, tier) > 0;
                foreach (var test in tests)
                    listed[test] = listed.GetValueOrDefault(test, true) && tierTrimmed;
            }
        }

        var selected = new List<string>();
        var trimmed = new List<string>();
        var unselected = new List<string>();
        foreach (var test in failedTests)
            (listed.TryGetValue(test, out var allTrimmed) ? allTrimmed ? trimmed : selected : unselected).Add(test);
        return new(selected, trimmed, unselected);
    }

    private static JsonElement? Parse(string json)
    {
        try
        {
            var root = JsonDocument.Parse(json).RootElement;
            return root.ValueKind == JsonValueKind.Object ? root : null;
        }
        catch (JsonException) { return null; }
    }

    private static CheckKey? Key(JsonElement e) =>
        e.TryGetProperty("task", out var task) && task.TryGetInt32(out var t) &&
        e.TryGetProperty("attempt", out var attempt) && attempt.TryGetInt32(out var a) &&
        e.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
            ? new CheckKey(t, a, command.GetString()!) : null;

    private static IEnumerable<(string Tier, List<string> Tests)> Tiers(JsonElement selection)
    {
        yield return ("direct", Strings(selection, "direct"));
        yield return ("oneHop", Strings(selection, "oneHop"));
        if (selection.TryGetProperty("unmappable", out var lists) && lists.ValueKind == JsonValueKind.Array)
            foreach (var list in lists.EnumerateArray())
                yield return ("unmappable", ReadStrings(list));
    }

    private static List<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var list) ? ReadStrings(list) : [];

    private static List<string> ReadStrings(JsonElement list) =>
        list.ValueKind == JsonValueKind.Array ? [.. list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];

    private static int Count(JsonElement? evidence, string tier) =>
        evidence is { } e && e.TryGetProperty("trimmed", out var trimmed) && trimmed.ValueKind == JsonValueKind.Object &&
        trimmed.TryGetProperty(tier, out var n) && n.TryGetInt32(out var count) ? count : 0;
}
