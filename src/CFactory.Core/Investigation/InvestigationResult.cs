using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// The result read from an investigator's final message. The factory, not the investigator, decides the outcome: a
/// specification needs clarification when any gap is <see cref="GapSeverity.Blocking"/>.
/// </summary>
public sealed record InvestigationResult(string Summary, IReadOnlyList<Criterion> Criteria,
    IReadOnlyList<Gap> Gaps, IReadOnlyList<ExpectedArea> Areas, IReadOnlyList<TaskDraft> Tasks)
{
    public const string NoCriteriaProblem = "No acceptance criteria could be found or derived.";

    /// <summary>The start of the problem of the factory's note on a plan that uses every task maxTasks allows.</summary>
    public const string LargePbiProblemStart = "Large PBI: the plan uses all";

    public bool NeedsClarification => BlockingCount > 0;

    public int BlockingCount => Gaps.Count(g => g.Severity == GapSeverity.Blocking);

    /// <summary>
    /// Null when the text is unreadable. Ids that are missing or repeated (ignoring case) are renumbered AC1, AC2, ...;
    /// a test criterion without verify commands gets a blocking gap rather than being downgraded; no criteria gives a blocking gap.
    /// Tasks: no tasks, or an empty list, gives the one task with the run's title. Tasks that are not valid make a
    /// clear result unreadable, and give the one task when the result needs clarification. A clear plan of more than
    /// one task that uses all maxTasks tasks gets a note from the factory.
    /// </summary>
    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle) =>
        Parse(finalText, hasVerifyCommands, maxTasks, runTitle, null, out _);

    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle, int maxAcceptanceCriteria) =>
        Parse(finalText, hasVerifyCommands, maxTasks, runTitle, null, maxAcceptanceCriteria, out _);

    /// <summary>As Parse; when the result is null because its task plan is not valid, planRejection tells why, else it is null.</summary>
    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle,
        out string? planRejection) =>
        Parse(finalText, hasVerifyCommands, maxTasks, runTitle, null, null, out planRejection);

    /// <summary>As Parse, with the names of the repository's external dependencies a task may be blocked on.</summary>
    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle,
        IReadOnlyList<string>? dependencies, out string? planRejection) =>
        Parse(finalText, hasVerifyCommands, maxTasks, runTitle, dependencies, null, out planRejection);

    public static InvestigationResult? Parse(string? finalText, bool hasVerifyCommands, int maxTasks, string runTitle,
        IReadOnlyList<string>? dependencies, int? maxAcceptanceCriteria, out string? planRejection,
        IReadOnlyList<Gap>? deliveryGaps = null)
    {
        planRejection = null;
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        if (!root.TryGetProperty("criteria", out var criteriaItems) || criteriaItems.ValueKind != JsonValueKind.Array) return null;
        if (!root.TryGetProperty("gaps", out var gapItems) || gapItems.ValueKind != JsonValueKind.Array) return null;

        var criteria = new List<Criterion>();
        foreach (var item in criteriaItems.EnumerateArray())
        {
            if (ReadCriterion(item) is not { } criterion) return null;
            criteria.Add(criterion);
        }
        var gaps = new List<Gap>();
        foreach (var item in gapItems.EnumerateArray())
        {
            if (ReadGap(item) is not { } gap) return null;
            gaps.Add(gap);
        }
        var areas = new List<ExpectedArea>();
        if (root.TryGetProperty("areas", out var areaItems) && areaItems.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in areaItems.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object && Text(item, "path") is { } path && !string.IsNullOrWhiteSpace(path))
                    areas.Add(new ExpectedArea(path, Text(item, "why")));
            }
        }

        var map = Renumber(criteria, gaps);
        if (!hasVerifyCommands) RequireVerifyCommands(criteria, gaps);
        if (criteria.Count == 0) gaps.Add(new Gap(GapSeverity.Blocking, null, NoCriteriaProblem, null));
        var effectiveMaxCriteria = Math.Max(1, maxAcceptanceCriteria ?? int.MaxValue);
        if (criteria.Count > effectiveMaxCriteria)
        {
            var parts = Enumerable.Range(0, (criteria.Count + effectiveMaxCriteria - 1) / effectiveMaxCriteria)
                .Select(i =>
                {
                    var idsInPart = criteria.Skip(i * effectiveMaxCriteria).Take(effectiveMaxCriteria).Select(c => c.Id);
                    return $"Part {i + 1}: {System.Text.Json.JsonSerializer.Serialize(idsInPart)}";
                });
            gaps.Add(new Gap(GapSeverity.Blocking, null,
                $"The investigation returned {criteria.Count} acceptance criteria, exceeding the effective limit of {effectiveMaxCriteria}. Count-based starting point: {string.Join("; ", parts)}. The operator must review this partition for cohesion and dependencies; it is not a validated plan.", null));
        }

        if (deliveryGaps is not null) gaps.AddRange(deliveryGaps);
        var clear = !gaps.Any(g => g.Severity == GapSeverity.Blocking);
        List<string> ids = [.. criteria.Select(c => c.Id)];
        IReadOnlyList<TaskDraft>? tasks = [];
        string? reason = null;
        if (root.TryGetProperty("tasks", out var taskItems) && taskItems.ValueKind != JsonValueKind.Null)
        {
            // Manual criteria need no task: they may be work outside the repository.
            var mustCover = new HashSet<string>(
                criteria.Where(c => c.Check != CriterionCheck.Manual).Select(c => c.Id), StringComparer.OrdinalIgnoreCase);
            tasks = TaskPlan.Read(taskItems, ids, mustCover, maxTasks, map, dependencies, out reason);
        }
        // A clear result stands on its plan; a result that needs clarification stops for its gaps, not for its plan.
        if (tasks is null && clear)
        {
            planRejection = reason;
            return null;
        }
        if (tasks is null || tasks.Count == 0)
            tasks = [TaskPlan.Single(runTitle, ids)];
        else if (clear && tasks.Count > 1 && tasks.Count == maxTasks)
            gaps.Add(new Gap(GapSeverity.Note, null, $"{LargePbiProblemStart} {maxTasks} tasks allowed by maxTasks.",
                "The tasks may be larger than one commit."));

        if (clear)
        {
            foreach (var criterion in criteria)
            {
                var owner = criterion.Verification?.Ownership;
                var requesters = tasks.Where(t => t.Evidence is { } e && e.Criterion == criterion.Id &&
                    (e.FixtureFiles?.Count > 0 || e.RequiredCases?.Count > 0)).Select(t => t.Title).ToArray();
                if (requesters.Any(title => !title.Equals(owner, StringComparison.OrdinalIgnoreCase)))
                {
                    planRejection = $"Verification for {criterion.Id} must name the task requesting fixture execution as its owner. " +
                        $"Use exactly one title. Consolidate execution requests under one covering task. Requesters: {string.Join("; ", requesters)}.";
                    return null;
                }
                if (owner is null || owner.Equals("unknown", StringComparison.OrdinalIgnoreCase)) continue;
                if (owner.Equals("none", StringComparison.OrdinalIgnoreCase))
                {
                    if (!criterion.Verification!.Gaps.Equals("none", StringComparison.OrdinalIgnoreCase))
                    {
                        planRejection = $"Verification for {criterion.Id} has gaps or unknown evidence but no owner.";
                        return null;
                    }
                    continue;
                }
                if (!tasks.Any(t => t.Title.Equals(owner, StringComparison.OrdinalIgnoreCase) &&
                    t.Criteria.Contains(criterion.Id, StringComparer.OrdinalIgnoreCase)))
                {
                    var covering = tasks.Where(t => t.Criteria.Contains(criterion.Id, StringComparer.OrdinalIgnoreCase)).Select(t => t.Title);
                    planRejection = $"Verification owner '{owner}' for {criterion.Id} is not a task covering that criterion. " +
                        $"Use exactly one title, not a combination. Covering tasks: {string.Join("; ", covering)}.";
                    return null;
                }
            }
        }
        return new InvestigationResult(Text(root, "summary") ?? "", criteria, gaps, areas, tasks);
    }

    /// <summary>The specification of a run; the outcome is Clear or NeedsClarification.</summary>
    public Specification ToSpecification(long executionId) =>
        new(executionId, NeedsClarification ? SpecificationOutcome.NeedsClarification : SpecificationOutcome.Clear,
            Summary, Criteria, Gaps, Areas);

    /// <summary>
    /// Renumbers the criteria when needed and returns the mapping for a task's criterion id: an id that names one
    /// criterion gives its new id, an id that names more than one gives null, any other id is kept.
    /// </summary>
    private static Func<string, string?> Renumber(List<Criterion> criteria, List<Gap> gaps)
    {
        var ids = criteria.Select(c => c.Id).ToList();
        var mustRenumber = ids.Any(string.IsNullOrWhiteSpace)
            || ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count;
        if (!mustRenumber) return id => id;

        List<int> Matches(string reference) =>
            [.. ids.Select((id, index) => (id, index))
                .Where(x => string.Equals(x.id, reference, StringComparison.OrdinalIgnoreCase)).Select(x => x.index)];

        for (var i = 0; i < gaps.Count; i++)
        {
            var reference = gaps[i].Criterion;
            if (reference is null) continue;
            var matches = Matches(reference);
            if (matches.Count == 1) gaps[i] = gaps[i] with { Criterion = $"AC{matches[0] + 1}" };
        }
        for (var i = 0; i < criteria.Count; i++) criteria[i] = criteria[i] with { Id = $"AC{i + 1}" };

        return reference => Matches(reference) switch
        {
            [var index] => $"AC{index + 1}",
            [] => reference,
            _ => null,
        };
    }

    private static void RequireVerifyCommands(List<Criterion> criteria, List<Gap> gaps)
    {
        foreach (var criterion in criteria.Where(c => c.Check == CriterionCheck.Test))
            gaps.Add(new Gap(GapSeverity.Blocking, criterion.Id,
                $"Criterion {criterion.Id} requires automated verification, but the repository has no verify commands. Configure the required verification or obtain an operator decision; it has not passed.", null));
    }

    private static Criterion? ReadCriterion(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var text = Text(item, "text");
        if (string.IsNullOrWhiteSpace(text)) return null;
        CriterionCheck check;
        switch (Text(item, "check")?.ToLowerInvariant())
        {
            case "test": check = CriterionCheck.Test; break;
            case "review": check = CriterionCheck.Review; break;
            case "manual": check = CriterionCheck.Manual; break;
            default: return null;
        }
        VerificationPlan? verification = null;
        if (item.TryGetProperty("verification", out var plan) && plan.ValueKind != JsonValueKind.Null)
        {
            if (plan.ValueKind != JsonValueKind.Object) return null;
            var risk = Text(plan, "risk");
            var existing = Text(plan, "existingEvidence");
            var gaps = Text(plan, "gaps");
            var level = Text(plan, "level");
            var ownership = Text(plan, "ownership");
            if (string.IsNullOrWhiteSpace(risk) || string.IsNullOrWhiteSpace(existing) ||
                string.IsNullOrWhiteSpace(gaps) || string.IsNullOrWhiteSpace(level) ||
                string.IsNullOrWhiteSpace(ownership)) return null;
            verification = new VerificationPlan(risk.Trim(), existing.Trim(), gaps.Trim(), level.Trim(), ownership.Trim());
        }
        verification ??= VerificationPlan.Unknown;
        return new Criterion(Text(item, "id") ?? "", text, Text(item, "source"), check, Text(item, "how"), verification);
    }

    private static Gap? ReadGap(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var problem = Text(item, "problem");
        if (string.IsNullOrWhiteSpace(problem)) return null;
        var assumption = Text(item, "assumption");
        GapSeverity severity;
        switch (Text(item, "severity")?.ToLowerInvariant())
        {
            case "blocking": severity = GapSeverity.Blocking; break;
            case "note":
                if (string.IsNullOrWhiteSpace(assumption)) return null;
                severity = GapSeverity.Note;
                break;
            default: return null;
        }
        var criterion = Text(item, "criterion");
        return new Gap(severity, string.IsNullOrWhiteSpace(criterion) ? null : criterion, problem, assumption);
    }

    /// <summary>The member when it is a JSON string; null when it is missing or of another type.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
