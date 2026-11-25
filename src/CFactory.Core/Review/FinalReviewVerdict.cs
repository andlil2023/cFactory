using System.Text.Json;

namespace CFactory.Core;

/// <summary>The judgement of one specification criterion by the final review.</summary>
public sealed record CriterionResult(string Id, bool Met, string Reason);

/// <summary>
/// The verdict read from the final-review agent's last message. The factory decides the outcome, not the agent: the
/// verdict is approved only when every criterion is met and no finding is <see cref="RuleSeverity.Must"/>.
/// </summary>
public sealed record FinalReviewVerdict(string Summary, IReadOnlyList<CriterionResult> Criteria,
    IReadOnlyList<ReviewFinding> Findings)
{
    public int UnmetCount => Criteria.Count(c => !c.Met);

    public int MustCount => Findings.Count(f => f.Severity == RuleSeverity.Must);

    public bool Approved => UnmetCount == 0 && MustCount == 0;

    /// <summary>
    /// Null when the text is unreadable: no JSON object at the end, a malformed criterion or finding, an unknown or
    /// repeated criterion id, or a criterion of <paramref name="criteriaIds"/> without an entry. The agent's own
    /// "approved" is ignored. Entries come back in the order of <paramref name="criteriaIds"/>.
    /// </summary>
    public static FinalReviewVerdict? Parse(string? finalText, IReadOnlyList<string> criteriaIds, IReadOnlyList<Rule> given)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        var byId = new Dictionary<string, CriterionResult>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("criteria", out var entries))
        {
            if (entries.ValueKind != JsonValueKind.Array) return null;
            foreach (var entry in entries.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object) return null;
                var id = ReviewVerdict.Text(entry, "id");
                if (id is null) return null;
                var known = criteriaIds.FirstOrDefault(c => string.Equals(c, id, StringComparison.OrdinalIgnoreCase));
                if (known is null) return null;
                if (!entry.TryGetProperty("met", out var met) ||
                    met.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                if (!byId.TryAdd(known, new CriterionResult(known, met.GetBoolean(), ReviewVerdict.Text(entry, "reason") ?? "")))
                    return null;
            }
        }
        if (criteriaIds.Any(id => !byId.ContainsKey(id))) return null;

        if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReviewVerdict.ReadFinding(item, given) is not { } finding) return null;
            findings.Add(finding);
        }
        return new FinalReviewVerdict(ReviewVerdict.Text(root, "summary") ?? "",
            criteriaIds.Select(id => byId[id]).ToList(), findings);
    }
}
