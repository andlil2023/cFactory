using System.Text.Json;

namespace CFactory.Core;

/// <summary>One place owns relevance, priority, omission accounting and the serialized appendix limit.</summary>
internal static class TaskTestEvidenceFormatter
{
    internal const int MaxCharacters = 48_000;

    private static (SelectedTestActual Row, int Priority)[] Candidates(TaskTestVerificationEvidence evidence, IReadOnlyList<string> changed,
        Func<SelectedTestActual, bool>? relevant = null)
    {
        var hints = (evidence.ReviewFixtures ?? []).Concat(evidence.Classes).Concat(changed
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFileNameWithoutExtension(p.Replace('\\', '/')).Split('.')[0])
            .Where(n => n.EndsWith("Tests", StringComparison.Ordinal))).ToHashSet(StringComparer.Ordinal);
        bool Known(SelectedTestActual row)
        {
            var end = row.Method.LastIndexOf('.');
            return end > 0 && row.Method[..end].Split(['.', '+']).Any(hints.Contains);
        }
        // Include directly referenced methods before trimming unrelated passes. A configured
        // report has no selection classes, and a source file need not match its fixture name.
        return evidence.Results.Select(r => (Row: r, Priority: r.Outcome != SelectedTestOutcome.Passed ? 0 : Known(r) ? 1 : 2))
            .Where(r => evidence.FallbackReason is not null || r.Priority < 2 || relevant?.Invoke(r.Row) == true).OrderBy(r => r.Priority).ToArray();
    }

    internal static TaskTestVerificationEvidence Project(TaskTestVerificationEvidence evidence, IReadOnlyList<string> changed, int budget,
        Func<SelectedTestActual, bool>? relevant = null)
    {
        var candidates = Candidates(evidence, changed, relevant).Select(r => r.Row).ToArray();
        var kept = new List<SelectedTestActual>();
        var remaining = Math.Max(0, budget);
        foreach (var row in candidates)
        {
            var size = JsonSerializer.Serialize(row, TaskTestVerificationEvidence.Json).Length + 1;
            if (size > remaining) continue; // An oversized row must not hide later short outcomes.
            kept.Add(row);
            remaining -= size;
        }
        var omitted = evidence.OmittedPotentiallyRelevantResults + candidates.Length - kept.Count;
        return evidence with
        {
            Results = kept,
            OmittedResults = evidence.OmittedResults + evidence.Results.Count - candidates.Length,
            OmittedPotentiallyRelevantResults = omitted,
            EvidenceLimited = evidence.EvidenceLimited || omitted > 0
        };
    }

    private static bool Mentions(string text, string identity)
    {
        static bool Identifier(char c) => char.IsLetterOrDigit(c) || c == '_';
        for (var start = 0; start < text.Length;)
        {
            var at = text.IndexOf(identity, start, StringComparison.Ordinal);
            if (at < 0) return false;
            var end = at + identity.Length;
            if ((at == 0 || !Identifier(text[at - 1])) && (end == text.Length || !Identifier(text[end]))) return true;
            start = end;
        }
        return false;
    }

    internal static string Format(IReadOnlyList<TaskTestVerificationEvidence> evidence, IReadOnlyList<string> changed,
        IReadOnlyList<string>? reviewReferences = null, IReadOnlySet<string>? declaredMethods = null,
        IReadOnlyList<SelectedTest>? requiredCases = null)
    {
        var empty = evidence.Select(e => Project(e, changed, 0, Relevant)).ToArray();
        var envelopes = JsonSerializer.Serialize(empty, TaskTestVerificationEvidence.Json).Length;
        // Every envelope already includes all omission counters. Adding rows only decreases
        // their digit counts; reserve one extra character for true -> false per entry.
        var budget = (long)MaxCharacters - envelopes - evidence.Count;
        if (budget < 0)
        {
            return JsonSerializer.Serialize(new[] { new
            {
                scope = "summaries omitted; full reasons and outcomes retained in durable test-impact-evidence output",
                evidenceLimited = true,
                omittedCommands = evidence.Count,
                omittedPotentiallyRelevantResults = empty.Sum(e => (long)e.OmittedPotentiallyRelevantResults),
                omittedResults = empty.Sum(e => (long)e.OmittedResults)
            } }, TaskTestVerificationEvidence.Json);
        }
        var kept = evidence.Select(_ => new List<SelectedTestActual>()).ToArray();
        // Priority applies across commands too: an earlier unknown full suite must not
        // consume the entire budget before a later known fixture/non-pass is considered.
        // References and declarations are display hints, never selection inputs,
        // execution proof or approval decisions.
        bool Referenced(SelectedTestActual row)
        {
            var method = row.Method[(row.Method.LastIndexOf('.') + 1)..];
            return !string.IsNullOrEmpty(method) && (reviewReferences ?? []).Any(text =>
                Mentions(text, row.Method) || Mentions(text, method));
        }
        // An existing required test need not be changed, mentioned in a finding or named after its file.
        bool Required(SelectedTestActual row) => requiredCases?.Any(c => c.Project == row.Project &&
            c.Method == row.Method && (c.CaseName is null || c.CaseName == row.TestName)) == true;
        bool Mentioned(SelectedTestActual row)
        {
            var end = row.Method.LastIndexOf('.');
            var start = end > 0 ? row.Method.LastIndexOf('.', end - 1) + 1 : 0;
            return declaredMethods?.Contains(row.Method[start..]) == true || Referenced(row);
        }
        bool Relevant(SelectedTestActual row) => Required(row) || Mentioned(row);
        int Priority(SelectedTestActual row, int fixturePriority)
        {
            if (fixturePriority == 0) return 0; // Non-pass.
            if (Required(row)) return 1;
            return Mentioned(row) ? 2 : fixturePriority + 2;
        }
        var candidates = evidence.SelectMany((e, i) => Candidates(e, changed, Relevant).Select(r =>
            (Index: i, r.Row, Priority: Priority(r.Row, r.Priority))))
            .OrderBy(r => r.Priority);
        foreach (var candidate in candidates)
        {
            var size = JsonSerializer.Serialize(candidate.Row, TaskTestVerificationEvidence.Json).Length + 1;
            if (size > budget) continue;
            kept[candidate.Index].Add(candidate.Row);
            budget -= size;
        }
        var projected = empty.Select((e, i) => e with
        {
            Results = kept[i],
            OmittedPotentiallyRelevantResults = e.OmittedPotentiallyRelevantResults - kept[i].Count,
            EvidenceLimited = evidence[i].EvidenceLimited || e.OmittedPotentiallyRelevantResults > kept[i].Count
        }).ToArray();
        var json = JsonSerializer.Serialize(projected, TaskTestVerificationEvidence.Json);
        if (json.Length > MaxCharacters) throw new InvalidOperationException("Verification evidence size accounting failed.");
        return json;
    }
}
