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
    /// On a first ordinary review, a must without a supplied rule needs structured evidence for an applicable criterion
    /// or a regression scenario. This ID-only overload does not establish a criterion's test kind.
    /// </summary>
    public static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given, IReadOnlyCollection<string>? criteria = null) =>
        ParseFirst(finalText, given, criteria?.Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(id => id, _ => CriterionCheck.Review, StringComparer.OrdinalIgnoreCase));

    public static ReviewVerdict? ParseFirst(string? finalText, IReadOnlyList<Rule> given, IReadOnlyDictionary<string, CriterionCheck>? criteria)
    {
        var scoped = criteria?.Where(pair => pair.Value != CriterionCheck.Manual)
            .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().Value, StringComparer.OrdinalIgnoreCase);
        return Parse(finalText, given, (item, finding) => WithPlanConflict(item, GroundFirstReview(item, finding, given, scoped)), ordinary: true);
    }

    // A new repair regression uses file/line for the causal edit and the same scenario fields as a first review.
    // A recurrence uses origin "unresolved", priorBlockerId and an unresolved object with trigger/failure for the current case.
    internal static async Task<ReviewVerdict?> ParseRepairAsync(string? finalText, IReadOnlyList<Rule> given,
        IReadOnlyDictionary<string, CriterionCheck> criteria, Review previous, RepairLineMap? delta,
        Func<string, CancellationToken, Task<int?>>? countPostImageLines, CancellationToken ct)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null || ReadFindings(document.RootElement, given) is not { } items) return null;

        var priorIds = ReviewFeedback.Checklist(previous.ExecutionId, previous.Findings)
            .Where(entry => entry.Id is not null).ToDictionary(entry => entry.Id!, entry => entry.Finding, StringComparer.Ordinal);
        var findings = new List<ReviewFinding>(items.Count);
        foreach (var (item, finding) in items)
        {
            ct.ThrowIfCancellationRequested();
            var location = delta is null ? RepairLocation.Unknown
                : await delta.LocateAsync(finding.File, finding.Line, countPostImageLines, ct);
            var grounded = WithPlanConflict(item, GroundRepair(item, finding, given, criteria, priorIds, previous.Rules, location));
            if (grounded.MissingExecutionEvidence && grounded.Severity != RuleSeverity.Must) return null;
            findings.Add(grounded);
        }
        return new ReviewVerdict(Text(document.RootElement, "summary") ?? "", findings);
    }

    // A malformed optional annotation cannot invalidate a verdict or grant a planner call.
    private static ReviewFinding WithPlanConflict(JsonElement item, ReviewFinding finding)
    {
        if (finding.Severity != RuleSeverity.Must || item.EnumerateObject().Count(p => p.NameEquals("planConflict")) != 1 ||
            !item.TryGetProperty("planConflict", out var conflict) || conflict.ValueKind != JsonValueKind.Object ||
            conflict.EnumerateObject().Count() != 4 || !conflict.TryGetProperty("task", out var task) ||
            task.ValueKind != JsonValueKind.Number || !task.TryGetInt32(out var number) || number <= 0 ||
            !conflict.TryGetProperty("owner", out var owner) ||
            OptionalText(conflict, "prerequisite")?.Trim() is not { Length: > 0 and <= 400 } prerequisite ||
            OptionalText(conflict, "whyBefore")?.Trim() is not { Length: > 0 and <= 600 } why || prerequisite == why) return finding;
        int? target = null;
        if (owner.ValueKind != JsonValueKind.Null)
        {
            if (owner.ValueKind != JsonValueKind.Number || !owner.TryGetInt32(out var id) || id <= 0 || id == number) return finding;
            target = id;
        }
        return finding with { PlanConflict = new(number, target, prerequisite, why) };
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
                Recheck = ReadRecheck(item),
                Severity = origin == "late" && !NamesGivenRule(finding, given) ? RuleSeverity.Should : finding.Severity,
            };
        });

    private static ReviewVerdict? Parse(string? finalText, IReadOnlyList<Rule> given,
        Func<JsonElement, ReviewFinding, ReviewFinding> normalize, bool ordinary = false)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        if (!TryReadItems(root, out var items)) return null;
        var findings = new List<ReviewFinding>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding || ordinary && MissingExecutionFlag(item, finding)) return null;
            var grounded = normalize(item, finding);
            if (grounded.MissingExecutionEvidence && grounded.Severity != RuleSeverity.Must) return null;
            findings.Add(grounded);
        }
        return new ReviewVerdict(Text(root, "summary") ?? "", findings);
    }

    // Do not let a missing flag silently downgrade an execution blocker to advice.
    private static bool MissingExecutionFlag(JsonElement item, ReviewFinding finding) =>
        finding.Severity == RuleSeverity.Must && !finding.MissingExecutionEvidence &&
        item.TryGetProperty("criterionEvidence", out var evidence) && evidence.ValueKind == JsonValueKind.Object &&
        OptionalText(evidence, "kind") == "execution-evidence";

    // A diagnostic for the existing read-only retry. Never interpolate untrusted verdict text.
    internal static string RetryGuidance(string? text, bool ordinary)
    {
        using var document = FinalJson.LastObject(text);
        if (document is null || !TryReadItems(document.RootElement, out var items))
            return "Return one final JSON object with a findings array, without trailing text.";
        if (ordinary && items.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.Object &&
            (item.TryGetProperty("missingExecutionEvidence", out _) ||
             item.TryGetProperty("criterionEvidence", out var evidence) && evidence.ValueKind == JsonValueKind.Object &&
             OptionalText(evidence, "kind") == "execution-evidence")))
            return "Check missingExecutionEvidence on each finding. It requires an independently grounded must. " + ExecutionEvidenceInstructions;
        return "Check every finding: severity must be must or should, problem must be nonblank, and missingExecutionEvidence may be true only on an independently grounded must.";
    }

    internal const string ExecutionEvidenceInstructions =
        "For a criterion-only blocker solely about unavailable required execution, use an assigned test criterion, " +
        "missingExecutionEvidence:true and criterionEvidence with kind execution-evidence, nonblank trigger naming the required observation and nonblank failure describing the missing outcome. " +
        "Do not use this kind for missing tests, weak assertions, defects or observed failures.";

    private static bool TryReadItems(JsonElement root, out JsonElement items) =>
        root.TryGetProperty("findings", out items) && items.ValueKind == JsonValueKind.Array;

    private static List<(JsonElement Item, ReviewFinding Finding)>? ReadFindings(JsonElement root, IReadOnlyList<Rule> given)
    {
        if (!TryReadItems(root, out var items)) return null;
        var findings = new List<(JsonElement, ReviewFinding)>();
        foreach (var item in items.EnumerateArray())
        {
            if (ReadFinding(item, given) is not { } finding || MissingExecutionFlag(item, finding)) return null;
            findings.Add((item, finding));
        }
        return findings;
    }

    private static ReviewFinding GroundFirstReview(JsonElement item, ReviewFinding finding, IReadOnlyList<Rule> given,
        IReadOnlyDictionary<string, CriterionCheck>? criteria)
    {
        if (finding.Severity != RuleSeverity.Must) return finding;
        if (NamesGivenRule(finding, given))
        {
            if (ReadScenario(item, "regression") is { } ruleScenario)
                finding = WithScenario(finding, "Regression", ruleScenario);
            return finding with { Grounding = "rule" };
        }
        if (ReadScenario(item, "regression") is { } scenario)
            return WithScenario(finding, "Regression", scenario) with { Grounding = "regression" };
        if (finding.Criterion is { } id && criteria is not null && criteria.TryGetValue(id, out var check) &&
            ReadCriterionEvidence(item, check) is { } evidence)
            return finding with { CriterionEvidence = evidence, Grounding = "criterion" };
        return finding with { Severity = RuleSeverity.Should, CriterionDemotionReason = finding.Criterion is null ? null : "Missing or invalid applicable criterion evidence" };
    }

    private static OrdinaryCriterionEvidence? ReadCriterionEvidence(JsonElement item, CriterionCheck check)
    {
        if (!item.TryGetProperty("criterionEvidence", out var value) || value.ValueKind != JsonValueKind.Object) return null;
        var kind = OptionalText(value, "kind");
        var trigger = OptionalText(value, "trigger");
        var failure = OptionalText(value, "failure");
        if (string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(failure)) return null;
        if (kind == "defect") return new(kind, trigger, failure);
        if (check != CriterionCheck.Test) return null;
        // Missing execution is a factory stop, not an assertion gap for the writer.
        if (kind == "execution-evidence" && PanelVerdict.MissingExecution(item) == true &&
            UniqueFields(item) && UniqueFields(value) && !item.TryGetProperty("inspection", out _) &&
            !value.TryGetProperty("inspection", out _)) return new(kind, trigger, failure);
        if (kind != "test-gap") return null;
        // Run 25: the reviewer supplied the complete inspection beside criterionEvidence.
        // Accept one unambiguous location only, then enforce exactly the same inspection contract.
        var nested = value.TryGetProperty("inspection", out var inspection);
        var sibling = item.TryGetProperty("inspection", out var alternate);
        if (nested == sibling || !UniqueFields(item) || !UniqueFields(value)) return null;
        if (sibling) inspection = alternate;
        if (inspection.ValueKind != JsonValueKind.Object || !UniqueFields(inspection)) return null;
        var result = OptionalText(inspection, "result");
        var missing = OptionalText(inspection, "missing");
        if (string.IsNullOrWhiteSpace(missing)) return null;
        if (result == "no-tests-found")
        {
            var searched = OptionalText(inspection, "searched");
            return string.IsNullOrWhiteSpace(searched) ? null : new(kind, trigger, failure, new(result, null, searched, missing));
        }
        if (result != "gap-found" || !inspection.TryGetProperty("inspectedTests", out var tests) || tests.ValueKind != JsonValueKind.Array) return null;
        var names = new List<string>();
        foreach (var test in tests.EnumerateArray())
        {
            string? name;
            try { name = test.ValueKind == JsonValueKind.String ? test.GetString() : null; }
            catch (InvalidOperationException) { return null; }
            if (string.IsNullOrWhiteSpace(name)) return null;
            names.Add(name);
        }
        return names.Count == 0 ? null : new(kind, trigger, failure, new(result, names, null, missing));
    }

    private static bool UniqueFields(JsonElement obj)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return obj.EnumerateObject().All(p => names.Add(p.Name));
    }

    private static ReviewFinding GroundRepair(JsonElement item, ReviewFinding finding, IReadOnlyList<Rule> given,
        IReadOnlyDictionary<string, CriterionCheck> criteria, Dictionary<string, ReviewFinding> priorIds,
        IReadOnlyList<string> priorRules, RepairLocation location)
    {
        var recurrence = ReadScenario(item, "unresolved");
        var priorId = OptionalText(item, "priorBlockerId");
        ReviewFinding? prior = null;
        var unresolved = recurrence is not null && priorId is not null && priorIds.TryGetValue(priorId, out prior);
        var criterionRequired = unresolved && prior is not null &&
            (prior.Grounding == "criterion" || (prior.Grounding is null && prior.Criterion is not null &&
                prior.Origin != "regression" && !WasGivenRule(prior, priorRules)));
        // A legacy first review did not save its ground. Require independent evidence now, not a reconstruction
        // from Problem, and never let this exception bypass the evidence contract for a known criterion blocker.
        var ambiguousLegacySource = unresolved && prior is not null && LegacyGroundingUnknown(prior, priorRules);
        var freshLegacyRegression = ambiguousLegacySource && finding.Severity == RuleSeverity.Must
            ? ReadScenarioFields(item, "regression") : null;
        var evidence = finding.Criterion is { } id && criteria.TryGetValue(id, out var check)
            ? ReadCriterionEvidence(item, check) : null;
        var regression = ReadScenario(item, "regression");
        var origin = unresolved ? "unresolved" : location switch
        {
            RepairLocation.Unchanged => "late",
            RepairLocation.Changed when regression is not null => "regression",
            _ => "unknown",
        };
        var severity = finding.Severity; // ReadFinding already applied the supplied rule's configured severity.
        var grounding = (string?)null;
        var demotion = (string?)null;
        if (NamesGivenRule(finding, given)) grounding = severity == RuleSeverity.Must ? "rule" : null;
        else if (unresolved)
        {
            if (!criterionRequired) { severity = RuleSeverity.Must; grounding = prior?.Grounding ?? (prior?.Origin == "regression" ? "regression" : "recurrence"); }
            else if (evidence is not null) { severity = RuleSeverity.Must; grounding = "criterion"; }
            else if (freshLegacyRegression is not null) { severity = RuleSeverity.Must; grounding = "regression"; }
            else
            {
                severity = RuleSeverity.Should;
                if (finding.Severity == RuleSeverity.Must)
                    demotion = ambiguousLegacySource ? "Legacy source has no saved ground; fresh criterion or independent regression evidence required"
                        : "Missing or invalid applicable criterion evidence";
            }
        }
        else if (origin == "regression") grounding = "regression";
        else if (origin != "late" && OptionalText(item, "origin") != "unresolved" && (!item.TryGetProperty("priorBlockerId", out var link) || link.ValueKind == JsonValueKind.Null) && (!item.TryGetProperty("unresolved", out var recheck) || recheck.ValueKind == JsonValueKind.Null) && evidence is not null)
            grounding = "criterion";
        else
        {
            severity = RuleSeverity.Should;
            if (finding.Severity == RuleSeverity.Must && finding.Criterion is not null) demotion = "Missing or invalid applicable criterion evidence or repair grounding";
        }

        // Keep verified-case evidence in the persisted finding and authoritative repair checklist.
        if (unresolved && recurrence is { } current)
        {
            finding = WithScenario(finding, $"Recheck of {priorId}", current) with { Recheck = ReadRecheck(item) };
            if (grounding == "regression" && freshLegacyRegression is { } fresh)
                finding = WithScenario(finding, "Fresh independent regression", fresh);
        }
        else if (regression is { } scenario)
            finding = WithScenario(finding, "Regression", scenario);
        return finding with { Origin = origin, Severity = severity, Grounding = severity == RuleSeverity.Must ? grounding : null,
            CriterionEvidence = severity == RuleSeverity.Must && grounding == "criterion" ? evidence : null, CriterionDemotionReason = demotion };
    }

    private static ReviewFinding WithScenario(ReviewFinding finding, string label, (string Trigger, string Failure) scenario) =>
        finding with { Problem = $"{finding.Problem}\n{label} trigger: {scenario.Trigger}\nObservable failure: {scenario.Failure}" };

    private static bool NamesGivenRule(ReviewFinding finding, IReadOnlyList<Rule> given) => given.Any(r => r.Id == finding.Rule);

    private static bool WasGivenRule(ReviewFinding finding, IReadOnlyList<string> given) =>
        finding.Rule is { } id && given.Contains(id, StringComparer.OrdinalIgnoreCase);

    internal static bool LegacyGroundingUnknown(ReviewFinding finding, IReadOnlyList<string> given) =>
        finding is { Origin: null, Grounding: null } && !string.IsNullOrWhiteSpace(finding.Criterion) && !WasGivenRule(finding, given);

    private static bool NamesCriterion(ReviewFinding finding, IReadOnlyCollection<string>? criteria) =>
        finding.Criterion is { } criterion && criteria?.Contains(criterion, StringComparer.OrdinalIgnoreCase) == true;

    // Presence is checkable here; the reviewer remains responsible for verifying the scenario against the code.
    // A link is a claim until checked against the exact preceding effective Must set.
    private static ReviewRecheck? ReadRecheck(JsonElement item) =>
        UniqueFields(item) && OptionalText(item, "priorBlockerId") is { Length: > 0 and <= 64 } id &&
        ReadScenario(item, "unresolved") is { } scenario && UniqueFields(item.GetProperty("unresolved"))
            ? new(id, scenario.Trigger, scenario.Failure) : null;

    private static (string Trigger, string Failure)? ReadScenario(JsonElement item, string origin) =>
        OptionalText(item, "origin") == origin ? ReadScenarioFields(item, origin) : null;

    private static (string Trigger, string Failure)? ReadScenarioFields(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var scenario) || scenario.ValueKind != JsonValueKind.Object) return null;
        var trigger = OptionalText(scenario, "trigger");
        var failure = OptionalText(scenario, "failure");
        return string.IsNullOrWhiteSpace(trigger) || string.IsNullOrWhiteSpace(failure) ? null : (trigger, failure);
    }

    internal static string? OptionalText(JsonElement item, string key)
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
        if (PanelVerdict.MissingExecution(item) is not { } missing || missing && severity != RuleSeverity.Must) return null;
        return new ReviewFinding(severity, rule, Text(item, "file"), Line(item), problem, Text(item, "fix"), Text(item, "criterion"))
            { MissingExecutionEvidence = missing };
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
