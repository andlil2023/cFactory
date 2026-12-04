using System.Globalization;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// The verdict read from a review agent's final message. The factory, not the reviewer, decides the outcome: the
/// attempt is approved when no finding is <see cref="RuleSeverity.Must"/>.
/// </summary>
public sealed record ReviewVerdict(string Summary, IReadOnlyList<ReviewFinding> Findings)
{
    public bool Approved => Findings.All(f => f.Severity != RuleSeverity.Must);

    /// <summary>
    /// Null when the text is unreadable. The verdict is one JSON object at the end of the text: text before it is
    /// allowed, after it only white space and one closing code fence. A finding naming a rule in
    /// <paramref name="given"/> (ignoring case) takes that rule's severity and its id as written in the rule file.
    /// On a first ordinary review, a must without a supplied rule needs an applicable criterion or a regression
    /// scenario (origin "regression" and a regression object with trigger and failure strings).
    /// </summary>
    public static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given, IReadOnlyCollection<string>? criteria = null) =>
        Parse(finalText, given, (item, finding) => GroundFirstReview(item, finding, given, criteria));

    // A new repair regression uses file/line for the causal edit and the same scenario fields as a first review.
    // A recurrence uses origin "unresolved", priorBlockerId and an unresolved object with trigger/failure for the current case.
    internal static async Task<ReviewVerdict?> ParseRepairAsync(string? finalText, IReadOnlyList<Rule> given,
        IReadOnlyCollection<string> criteria, Review previous, RepairLineMap? delta,
        Func<string, CancellationToken, Task<int?>>? countPostImageLines, CancellationToken ct)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null || ReadFindings(document.RootElement, given) is not { } items) return null;

        var priorIds = ReviewFeedback.Checklist(previous.ExecutionId, previous.Findings)
            .Select(entry => entry.Id).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var findings = new List<ReviewFinding>(items.Count);
        foreach (var (item, finding) in items)
        {
            ct.ThrowIfCancellationRequested();
            var location = delta is null ? RepairLocation.Unknown
                : await delta.LocateAsync(finding.File, finding.Line, countPostImageLines, ct);
            findings.Add(GroundRepair(item, finding, given, criteria, priorIds, location));
        }
        return new ReviewVerdict(Text(document.RootElement, "summary") ?? "", findings);
    }

    internal static ReviewVerdict? ParseFinalFix(string? finalText, IReadOnlyList<Rule> given, bool repair, bool hasBaseline) =>
        Parse(finalText, given, (item, finding) =>
        {
            if (!repair || finding.Severity != RuleSeverity.Must) return finding;
            var origin = Text(item, "origin") switch
            {
                "unresolved" => "unresolved",
                "regression" when hasBaseline => "regression",
                "late" when hasBaseline => "late",
                _ => "unknown",
            };
            return finding with
            {
                Origin = origin,
                Severity = origin == "late" && !NamesGivenRule(finding, given) ? RuleSeverity.Should : finding.Severity,
            };
        });

    private static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given,
        Func<JsonElement, ReviewFinding, ReviewFinding> normalize)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        if (!TryReadItems(root, out var items)) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding) return null;
            findings.Add(normalize(item, finding));
        }
        return new ReviewVerdict(Text(root, "summary") ?? "", findings);
    }

    private static bool TryReadItems(JsonElement root, out JsonElement items) =>
        root.TryGetProperty("findings", out items) && items.ValueKind == JsonValueKind.Array;

    private static List<(JsonElement Item, ReviewFinding Finding)>? ReadFindings(JsonElement root, IReadOnlyList<Rule> given)
    {
        if (!TryReadItems(root, out var items)) return null;
        var findings = new List<(JsonElement, ReviewFinding)>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding) return null;
            findings.Add((item, finding));
        }
        return findings;
    }

    private static ReviewFinding GroundFirstReview(JsonElement item, ReviewFinding finding, IReadOnlyList<Rule> given,
        IReadOnlyCollection<string>? criteria)
    {
        if (finding.Severity != RuleSeverity.Must) return finding;
        if (ReadScenario(item, "regression") is { } scenario)
            return WithScenario(finding, "Regression", scenario);
        return NamesGivenRule(finding, given) || NamesCriterion(finding, criteria)
            ? finding : finding with { Severity = RuleSeverity.Should };
    }

    private static ReviewFinding GroundRepair(JsonElement item, ReviewFinding finding, IReadOnlyList<Rule> given,
        IReadOnlyCollection<string> criteria, HashSet<string> priorIds, RepairLocation location)
    {
        var recurrence = ReadScenario(item, "unresolved");
        var priorId = OptionalText(item, "priorBlockerId");
        var unresolved = recurrence is not null && priorId is not null && priorIds.Contains(priorId);
        var regression = ReadScenario(item, "regression");
        var origin = unresolved ? "unresolved" : location switch
        {
            RepairLocation.Unchanged => "late",
            RepairLocation.Changed when regression is not null => "regression",
            _ => "unknown",
        };
        var severity = finding.Severity; // ReadFinding already applied the supplied rule's configured severity.
        if (!NamesGivenRule(finding, given))
        {
            if (unresolved) severity = RuleSeverity.Must;
            else if (origin == "late" || (origin != "regression" && !NamesCriterion(finding, criteria)))
                severity = RuleSeverity.Should;
        }

        // Keep verified-case evidence in the persisted finding and authoritative repair checklist.
        if (unresolved && recurrence is { } current)
            finding = WithScenario(finding, $"Recheck of {priorId}", current);
        else if (regression is { } scenario)
            finding = WithScenario(finding, "Regression", scenario);
        return finding with { Origin = origin, Severity = severity };
    }

    private static ReviewFinding WithScenario(ReviewFinding finding, string label, (string Trigger, string Failure) scenario) =>
        finding with { Problem = $"{finding.Problem}\n{label} trigger: {scenario.Trigger}\nObservable failure: {scenario.Failure}" };

    private static bool NamesGivenRule(ReviewFinding finding, IReadOnlyList<Rule> given) => given.Any(r => r.Id == finding.Rule);

    private static bool NamesCriterion(ReviewFinding finding, IReadOnlyCollection<string>? criteria) =>
        finding.Criterion is { } criterion && criteria?.Contains(criterion, StringComparer.OrdinalIgnoreCase) == true;

    // Presence is checkable here; the reviewer remains responsible for verifying the scenario against the code.
    private static (string Trigger, string Failure)? ReadScenario(JsonElement item, string origin)
    {
        if (OptionalText(item, "origin") != origin ||
            !item.TryGetProperty(origin, out var scenario) || scenario.ValueKind != JsonValueKind.Object)
            return null;

        var trigger = OptionalText(scenario, "trigger");
        var failure = OptionalText(scenario, "failure");
        return string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(failure) ? null : (trigger, failure);
    }

    private static string? OptionalText(JsonElement item, string key)
    {
        try { return Text(item, key); }
        catch (InvalidOperationException)
        {
            // GetString can reject an unpaired surrogate even after the document parsed successfully.
            return null;
        }
    }

    internal static ReviewFinding? ReadFinding(JsonElement item, IReadOnlyList<Rule> given)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var problem = Text(item, "problem");
        if (string.IsNullOrWhiteSpace(problem)) return null;
        RuleSeverity severity;
        switch (Text(item, "severity")?.ToLowerInvariant())
        {
            case "must": severity = RuleSeverity.Must; break;
            case "should": severity = RuleSeverity.Should; break;
            default: return null;
        }

        var rule = Text(item, "rule");
        if (rule is not null && given.FirstOrDefault(r => string.Equals(r.Id, rule, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            // A rule the reviewer was given decides the severity, whatever the reviewer wrote.
            severity = known.Severity;
            rule = known.Id;
        }
        return new ReviewFinding(severity, rule, Text(item, "file"), Line(item), problem, Text(item, "fix"), Text(item, "criterion"));
    }

    /// <summary>The member when it is a JSON string; null when it is missing or of another type.</summary>
    internal static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>A JSON number or a string holding a whole number; anything else is no line.</summary>
    private static int? Line(JsonElement element)
    {
        if (!element.TryGetProperty("line", out var value)) return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null,
        };
    }
}
