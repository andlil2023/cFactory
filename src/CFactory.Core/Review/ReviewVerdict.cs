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
    /// In a repair review with a baseline, a "must" finding of origin "late" that names no given rule becomes "should".
    /// </summary>
    public static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given, bool repair = false,
        bool hasBaseline = false, IReadOnlyCollection<string>? criteria = null) =>
        Parse(finalText, given, repair, hasBaseline, criteria, groundFirstReview: true);

    internal static ReviewVerdict? ParseFinalFix(string? finalText, IReadOnlyList<Rule> given, bool repair, bool hasBaseline) =>
        Parse(finalText, given, repair, hasBaseline, null, groundFirstReview: false);

    private static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given, bool repair, bool hasBaseline,
        IReadOnlyCollection<string>? criteria, bool groundFirstReview)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        if (!root.TryGetProperty("findings", out var items) || items.ValueKind != JsonValueKind.Array) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding) return null;
            if (repair && finding.Severity == RuleSeverity.Must)
            {
                var origin = Text(item, "origin") switch
                {
                    "unresolved" => "unresolved",
                    "regression" when hasBaseline => "regression",
                    "late" when hasBaseline => "late",
                    _ => "unknown",
                };
                finding = finding with { Origin = origin };
                // A defect that was already there when the earlier review passed over it does not cost another attempt:
                // it is kept as advice, and the final review still sees the whole change. A rule the reviewer was given
                // keeps its own severity. Run 57 showed why: each repair was answered with one more corner case.
                if (origin == "late" && !given.Any(r => r.Id == finding.Rule))
                    finding = finding with { Severity = RuleSeverity.Should };
            }
            else if (!repair && groundFirstReview && finding.Severity == RuleSeverity.Must)
            {
                if (ReadRegressionEvidence(item) is { } scenario)
                {
                    // Keep the concrete failure in the stored finding and authoritative repair checklist.
                    finding = finding with
                    {
                        Problem = $"{finding.Problem}\nRegression trigger: {scenario.Trigger}\nObservable failure: {scenario.Failure}",
                    };
                }
                else if (!given.Any(r => r.Id == finding.Rule) &&
                    (finding.Criterion is not { } criterion || criteria?.Contains(criterion, StringComparer.OrdinalIgnoreCase) != true))
                {
                    finding = finding with { Severity = RuleSeverity.Should };
                }
            }
            findings.Add(finding);
        }
        return new ReviewVerdict(Text(root, "summary") ?? "", findings);
    }

    // Presence is checkable here; the reviewer remains responsible for verifying the scenario against the code.
    private static (string Trigger, string Failure)? ReadRegressionEvidence(JsonElement item)
    {
        try
        {
            if (Text(item, "origin") != "regression" ||
                !item.TryGetProperty("regression", out var scenario) || scenario.ValueKind != JsonValueKind.Object)
                return null;

            var trigger = Text(scenario, "trigger");
            var failure = Text(scenario, "failure");
            return string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(failure) ? null : (trigger, failure);
        }
        catch (InvalidOperationException)
        {
            // GetString can reject an unpaired surrogate after the JSON document parsed successfully.
            // Malformed optional evidence cannot establish a regression or invalidate an independent ground.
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
