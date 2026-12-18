using System.Text.Json;

namespace CFactory.Core;

/// <summary>The judgement of one specification criterion by the final review.</summary>
public sealed record CriterionResult(string Id, bool Met, string Reason,
    IReadOnlyList<CriterionEvidence>? Evidence = null)
{
    /// <summary>What proves the judgement: tests or code. Empty when the reviewer gave none.</summary>
    public IReadOnlyList<CriterionEvidence> Evidence { get; init; } = Evidence ?? [];

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MissingExecutionEvidence { get; init; }

    public bool Equals(CriterionResult? other) =>
        other is not null && Id == other.Id && Met == other.Met && Reason == other.Reason &&
        MissingExecutionEvidence == other.MissingExecutionEvidence && Evidence.SequenceEqual(other.Evidence);

    public override int GetHashCode() => HashCode.Combine(Id, Met, Reason, Evidence.Count, MissingExecutionEvidence);
}

/// <summary>One piece of evidence: a repository-relative file, an optional line and a short note.</summary>
public sealed record CriterionEvidence(string File, int? Line, string Note);

/// <summary>
/// The verdict read from the final-review agent's last message. The factory decides the outcome, not the agent: the
/// verdict is approved only when every criterion is met and no finding is <see cref="RuleSeverity.Must"/>.
/// </summary>
public sealed record FinalReviewVerdict(string Summary, IReadOnlyList<CriterionResult> Criteria,
    IReadOnlyList<ReviewFinding> Findings)
{
    public int UnmetCount => Criteria.Count(c => !c.Met);

    public int MustCount => Findings.Count(f => f.Severity == RuleSeverity.Must);

    public bool Approved => ApprovedIgnoring(new HashSet<string>());

    /// <summary>Approved, where unmet criteria whose id is in <paramref name="dismissedCriteria"/> (ignoring case) do not count.</summary>
    public bool ApprovedIgnoring(IReadOnlySet<string> dismissedCriteria) =>
        MustCount == 0 &&
        Criteria.All(c => c.Met || dismissedCriteria.Any(d => string.Equals(d, c.Id, StringComparison.OrdinalIgnoreCase)));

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
                var evidence = ReadEvidence(entry);
                if (evidence is null || PanelVerdict.MissingExecution(entry) is not { } missing ||
                    (missing && met.GetBoolean())) return null;
                if (!byId.TryAdd(known, new CriterionResult(known, met.GetBoolean(),
                        ReviewVerdict.Text(entry, "reason") ?? "", evidence) { MissingExecutionEvidence = missing }))
                    return null;
            }
        }
        if (criteriaIds.Any(id => !byId.ContainsKey(id))) return null;

        if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (PanelVerdict.ReadPanelFinding(item, given) is not { } finding) return null;
            findings.Add(finding);
        }
        return new FinalReviewVerdict(ReviewVerdict.Text(root, "summary") ?? "",
            criteriaIds.Select(id => byId[id]).ToList(), findings);
    }

    // Null when malformed; a missing, null or empty list is an empty result.
    private static List<CriterionEvidence>? ReadEvidence(JsonElement criterion)
    {
        var list = new List<CriterionEvidence>();
        if (!criterion.TryGetProperty("evidence", out var items) || items.ValueKind == JsonValueKind.Null) return list;
        if (items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) return null;
            var file = ReviewVerdict.Text(item, "file");
            if (string.IsNullOrWhiteSpace(file)) return null;
            int? line = null;
            if (item.TryGetProperty("line", out var l) && l.ValueKind != JsonValueKind.Null)
            {
                if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out var n)) return null;
                line = n;
            }
            string note = "";
            if (item.TryGetProperty("note", out var nt) && nt.ValueKind != JsonValueKind.Null)
            {
                if (nt.ValueKind != JsonValueKind.String) return null;
                note = nt.GetString() ?? "";
            }
            list.Add(new CriterionEvidence(file, line, note));
        }
        return list;
    }
}
