namespace CFactory.Core;

/// <summary>Budget decoded command records across the description and selection labels of the active worker task.</summary>
internal static class AutomaticRepairBudget
{
    private static bool OneLine(string s) => s.AsSpan().IndexOfAny("\r\n\v\f\u0085\u2028\u2029") < 0;

    private static bool ValidNames(IReadOnlyList<string> names) => names.Count <= FinalCommandEvidence.MaxLines &&
        names.All(n => n.Length is > 0 and <= VerifyCommandCheck.MaxLineLength && OneLine(n)) &&
        names.Sum(n => n.Length + 1) <= FinalConsoleExcerpt.MaxCharacters + 1;

    private static bool Fits(string[] records, IReadOnlyList<string> labels) =>
        records.Length + labels.Count <= FinalCommandEvidence.MaxLines &&
        records.Sum(r => (long)r.Length + 1) + labels.Sum(n => (long)n.Length + 1) <= FinalConsoleExcerpt.MaxCharacters + 1L;

    private static IReadOnlyList<string> VisibleNames(string[] records, IReadOnlyList<string> names)
    {
        if (Fits(records, names)) return names;
        var included = FinalRunMisses.FailedTests(records).ToHashSet(StringComparer.Ordinal);
        return names.Where(n => !included.Contains(n)).ToArray();
    }

    internal static bool FitsStructured(FinalCommandEvidence evidence)
    {
        var lines = evidence.Diagnostic.ToArray();
        return ValidNames(evidence.FailedTests) && lines.All(OneLine) && Fits(lines, VisibleNames(lines, evidence.FailedTests));
    }

    internal static TaskEvidence? ForWorker(PlanTask task)
    {
        if (task.Evidence is not { FinalSuiteRepair: not null } e) return task.Evidence;
        // The verifier still receives the unmodified RequiredTests and assembly-qualified obligations.
        return e with { RequiredTests = e.RequiredTests is { Count: > 0 } names ? VisibleNames(task.Description.Split('\n'), names) : e.RequiredTests,
            FinalSuiteRepair = null };
    }

    internal static string? ConsoleText(string[] lines, IReadOnlyList<string> names)
    {
        if (!ValidNames(names) || !lines.All(OneLine)) return null;
        if (lines.Length == 0) return names.Count == 0 ? "(no console output)" : null;
        var excerpt = FinalConsoleExcerpt.Select(lines, names);
        var selected = excerpt.Split('\n');
        if (excerpt.Length == 0 && lines.Any(l => l.Length != 0)) return null;
        return Fits(selected, VisibleNames(selected, names)) ? excerpt : null;
    }
}
