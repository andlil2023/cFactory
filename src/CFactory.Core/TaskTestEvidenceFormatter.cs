using System.Text.Json;

namespace CFactory.Core;

/// <summary>One place owns relevance, priority, omission accounting and the serialized appendix limit.</summary>
internal static class TaskTestEvidenceFormatter
{
    internal const int MaxCharacters = 48_000;

    private static (SelectedTestActual Row, int Priority)[] Candidates(TaskTestVerificationEvidence evidence, IReadOnlyList<string> changed)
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
        // Declared names are priority hints only for unsafe fallback: inheritance and
        // file-local mangling can produce different runtime identities.
        return evidence.Results.Select(r => (Row: r, Priority: r.Outcome != SelectedTestOutcome.Passed ? 0 : Known(r) ? 1 : 2))
            .Where(r => evidence.FallbackReason is not null || r.Priority < 2).OrderBy(r => r.Priority).ToArray();
    }

    internal static TaskTestVerificationEvidence Project(TaskTestVerificationEvidence evidence, IReadOnlyList<string> changed, int budget)
    {
        var candidates = Candidates(evidence, changed).Select(r => r.Row).ToArray();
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

    internal static string Format(IReadOnlyList<TaskTestVerificationEvidence> evidence, IReadOnlyList<string> changed)
    {
        var empty = evidence.Select(e => Project(e, changed, 0)).ToArray();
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
        var candidates = evidence.SelectMany((e, i) => Candidates(e, changed).Select(r => (Index: i, r.Row, r.Priority))).OrderBy(r => r.Priority);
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
