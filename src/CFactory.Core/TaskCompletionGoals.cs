using System.Text.Json;
using System.Text.Json.Serialization;

namespace CFactory.Core;

/// <summary>A projection of the current task's persisted obligations, never a new plan or a verdict.</summary>
internal sealed record TaskCompletionGoals(int Task, long? SpecificationExecution, Criterion[] Criteria,
    Gap[] Constraints, TaskEvidence? PlannedEvidence, IReadOnlyList<AssignedBlocker> AssignedReview,
    AssignedBlocker[] CurrentReview, PanelRepairAssignment? Panel, IReadOnlyList<Intervention> OperatorDecisions)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal bool Actionable => Criteria.Any(c => c.Check != CriterionCheck.Manual) ||
        AssignedReview.Count > 0 || CurrentReview.Length > 0 || Panel?.Findings.Count > 0 || HasExecutionRequests;

    // A repair may introduce, rename or split tests that no previous plan could name.
    internal static bool ObserveCases(RunContext context) => context.Scope is { ObserveRepairResults: true } or { ObserveReviewResults: true }
        || From(context)?.HasExecutionRequests == true;

    internal bool HasExecutionRequests => PlannedEvidence is { } e &&
        (e.RequiredTests?.Count > 0 || e.RequiredCases?.Count > 0 || e.FixtureFiles?.Count > 0);

    internal static string? MissingAuthority(RunContext context)
    {
        if (context.Scope?.Task is not { } task || task.Evidence?.IsFinalCommandRepair == true) return null;
        if (context.FixRound is null && context.Specification is { } spec)
            foreach (var id in task.Criteria)
                if (spec.Criteria.Count(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) != 1)
                    return $"Assigned criterion '{id}' is missing or ambiguous in specification execution {spec.ExecutionId}.";
        return null;
    }

    internal static TaskCompletionGoals? From(RunContext context, Review? review = null,
        PanelRepairAssignment? panel = null, IReadOnlyList<Intervention>? decisions = null)
    {
        if (context.Scope?.Task is not { } task || task.Evidence?.IsFinalCommandRepair == true) return null;
        var spec = context.Specification;
        var owned = task.Criteria.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var criteria = spec?.Criteria.Where(c => owned.Contains(c.Id)).ToArray() ?? [];
        var example = task.Evidence;
        // Manual observations are not execution requests, even if a legacy example contains fixture hints.
        if (example is not null && criteria.Any(c =>
                c.Id.Equals(example.Criterion, StringComparison.OrdinalIgnoreCase) && c.Check == CriterionCheck.Manual))
            example = example with { FixtureFiles = null, RequiredCases = null, RequiredTests = null };
        return new(task.Number, spec?.ExecutionId, criteria,
            spec?.Gaps.Where(g => g.Criterion is null || owned.Contains(g.Criterion)).ToArray() ?? [],
            example, task.AssignedBlockers ?? [], AssignedBlocker.FromReview(review), panel, decisions ?? []);
    }

    internal string[] ExecutionRequests() => [.. PlannedEvidence?.FixtureFiles ?? [], .. PlannedEvidence?.RequiredTests ?? [],
        .. (PlannedEvidence?.RequiredCases ?? []).Select(c => $"{c.Project}: {c.Method}" + (c.CaseName is null ? "" : $" — {c.CaseName}"))];

    internal IEnumerable<string> Remaining(string? reason, bool stale = false, bool ready = false)
    {
        if (ready)
        {
            yield return "Await independent review of behavior and assertions.";
            yield break;
        }
        var action = stale ? "Reverify the current candidate; previous results are stale." : reason switch
        {
            "exit-code" or "timeout" or "failed-test-result" => "Repair the failed check and rerun verification.",
            "check-unavailable" => "Restore the configured verification capability.",
            "missing-required-result" => "Supply the missing passing execution evidence.",
            ReviewCheck.UnfinishedHandoffReason => "Finish the missing change or proof on the retained candidate before handoff.",
            ReviewCheck.BlockedHandoffReason => "Validate the reported impediment; it is not an authorized decision.",
            _ => null
        };
        if (action is not null) yield return action;
        if (AssignedReview.Count > 0 || CurrentReview.Length > 0 || Panel?.Findings.Count > 0)
            yield return "Resolve the open findings or dispute them with concrete counterevidence.";
        else if (action is null) yield return "Demonstrate the assigned behavior and submit it for verification.";
    }

    internal string Prompt(bool separateChecklist = false)
    {
        if (Criteria.Length == 0 && Constraints.Length == 0 && PlannedEvidence is null && !Actionable &&
            Panel is null && OperatorDecisions.Count == 0) return "";
        // The handoff contract carries the full findings once. Keep references here so
        // repair requests and the read model use the same authoritative identities.
        var body = separateChecklist ? JsonSerializer.Serialize(new
        {
            Task, SpecificationExecution, Criteria, Constraints, PlannedEvidence,
            assignedReview = AssignedReview.Select(b => new { b.Id }),
            currentReview = CurrentReview.Select(b => new { b.Id }), Panel, OperatorDecisions
        }, Json) : JsonSerializer.Serialize(this, Json);
        return "\n\nThe task_completion_goals block is the factory's task-local view of what remains to be demonstrated, not a second plan. " +
            "Keep all assigned goals in view after each repair. Use existing adequate implementation and tests where they prove the required behavior. " +
            "Test goals require suitable assertions and factory execution where configured; review goals require inspection; manual goals require the stated observation, not an invented test. " +
            "Planned examples and investigation evidence are not results. Panel criterion references are context only. " +
            "Operator decisions apply only as stated, latest applicable decision wins. Prior agent claims and historical check results do not prove this candidate. " +
            "The handoff requests evaluation; no additional status object is requested.\n<task_completion_goals>\n" +
            body + "\n</task_completion_goals>\n";
    }
}
