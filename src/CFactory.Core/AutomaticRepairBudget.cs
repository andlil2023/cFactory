using System.Text.Json;

namespace CFactory.Core;

/// <summary>Budget the automatic request, not just its description. Keep every selection identity or do not allocate.</summary>
internal static class AutomaticRepairBudget
{
    private static bool OneLine(string s) => s.AsSpan().IndexOfAny("\r\n\v\f\u0085\u2028\u2029") < 0;

    private static int CharactersLeft(IReadOnlyList<string> names)
    {
        if (names.Count > FinalCommandEvidence.MaxLines || names.Any(n => n.Length is 0 or > VerifyCommandCheck.MaxLineLength || !OneLine(n))) return -1;
        // Charge even recurring names at their JSON-escaped length. The internal assembly obligations
        // are persisted for the verifier but are not rendered in the agent's active task.
        return FinalConsoleExcerpt.MaxCharacters - (names.Count == 0 ? 0 : JsonSerializer.Serialize(names).Length);
    }

    internal static bool FitsStructured(FinalCommandEvidence evidence) => evidence.Diagnostic.All(OneLine) &&
        evidence.Diagnostic.Count + evidence.FailedTests.Count <= FinalCommandEvidence.MaxLines &&
        string.Join('\n', evidence.Diagnostic).Length <= CharactersLeft(evidence.FailedTests);

    internal static TaskEvidence? ForWorker(PlanTask task)
    {
        if (task.Evidence is not { FinalSuiteRepair: not null } e) return task.Evidence;
        var names = e.RequiredTests;
        if (names is { Count: > 0 })
        {
            var lines = task.Description.Split('\n');
            if (lines.Length + names.Count > FinalCommandEvidence.MaxLines)
            {
                var inHeaders = FinalRunMisses.FailedTests(lines).ToHashSet(StringComparer.Ordinal);
                names = names.Where(n => !inHeaders.Contains(n)).ToArray();
            }
        }
        return e with { RequiredTests = names, FinalSuiteRepair = null };
    }

    internal static string? ConsoleText(string[] lines, IReadOnlyList<string> names)
    {
        int chars = CharactersLeft(names), limit = FinalCommandEvidence.MaxLines;
        if (chars <= 0 || !lines.All(OneLine)) return null;
        if (lines.Length == 0) return names.Count == 0 ? "(no console output)" : null;
        var excerpt = FinalConsoleExcerpt.Select(lines, limit, chars);
        var selected = excerpt.Split('\n');
        var headers = FinalRunMisses.FailedTests(selected).ToHashSet(StringComparer.Ordinal);
        // ForWorker omits duplicate labels already delivered in a failure header at capacity.
        if (selected.Length + names.Count(n => !headers.Contains(n)) > limit)
        {
            if (names.Count == limit) return null;
            excerpt = FinalConsoleExcerpt.Select(lines, limit - names.Count, chars);
        }
        return excerpt.Length == 0 && lines.Any(l => l.Length != 0) ? null : excerpt;
    }
}
