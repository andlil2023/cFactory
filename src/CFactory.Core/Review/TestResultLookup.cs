using System.Text.Json;

namespace CFactory.Core;

/// <summary>Session-local, immutable view of complete authoritative rows, not the bounded prompt excerpt.</summary>
internal static class TestResultLookup
{
    internal const int MaxCharacters = 24_000;
    private const int PageSize = 50;
    internal static Func<string, int, CancellationToken, Task<string>> Bind(IReadOnlyList<TaskTestVerificationEvidence> evidence)
    {
        var snapshot = evidence.Select(e => e with { Results = e.Results.ToArray() }).ToArray();
        return (identity, offset, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(identity) || identity.Length > 1024 || offset < 0)
                return Task.FromResult("{\"status\":\"invalid-query\"}");
            var matches = snapshot.SelectMany(e => e.Results.Where(r => r.Method == identity || r.TestName == identity)
                .Select(r => new { e.Command, e.Scope, r.Method, r.TestName, r.Outcome })).ToArray();
            var rows = new List<object>();
            var next = Math.Min(offset, matches.Length);
            var oversized = 0;
            // Fixed headroom covers status/count fields, so JSON escaping cannot break the bound.
            var budget = MaxCharacters - 1024;
            while (next < matches.Length && rows.Count < PageSize)
            {
                var row = matches[next];
                var size = JsonSerializer.Serialize(row, TaskTestVerificationEvidence.Json).Length + 1;
                if (size > MaxCharacters - 1024) { oversized++; next++; continue; }
                if (size > budget) break;
                rows.Add(row);
                budget -= size;
                next++;
            }
            var json = JsonSerializer.Serialize(new
            {
                status = snapshot.Length == 0 ? "unavailable" : matches.Length == 0 ? "not-observed" : "observed",
                source = "current authoritative check pass; execution evidence, not proof of criterion coverage",
                sourceComplete = snapshot.Length > 0 && snapshot.All(e => !e.EvidenceLimited && e.OmittedResults == 0 && e.OmittedPotentiallyRelevantResults == 0),
                totalMatches = matches.Length, offset, nextOffset = next < matches.Length ? (int?)next : null,
                oversizedRows = oversized, results = rows
            }, TaskTestVerificationEvidence.Json);
            return Task.FromResult(json);
        };
    }
}
