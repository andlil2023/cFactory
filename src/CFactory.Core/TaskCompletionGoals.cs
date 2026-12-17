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
        var criteria = AssignedCriteria(task, spec);
        var example = task.Evidence;
        // Manual observations are not execution requests, even if a legacy example contains fixture hints.
        if (example is not null && criteria.Any(c =>
                c.Id.Equals(example.Criterion, StringComparison.OrdinalIgnoreCase) && c.Check == CriterionCheck.Manual))
            example = example with { FixtureFiles = null, RequiredCases = null, RequiredTests = null };
        return new(task.Number, spec?.ExecutionId, criteria,
            spec?.Gaps.Where(g => g.Criterion is null || owned.Contains(g.Criterion)).ToArray() ?? [],
            example, task.AssignedBlockers ?? [], AssignedBlocker.FromReview(review), panel, decisions ?? []);
    }

    internal static Criterion[] AssignedCriteria(PlanTask task, Specification? specification)
    {
        var owned = task.Criteria.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return specification?.Criteria.Where(c => owned.Contains(c.Id)).ToArray() ?? [];
    }

    internal string Prompt()
    {
        if (Criteria.Length == 0 && Constraints.Length == 0 && PlannedEvidence is null && !Actionable &&
            Panel is null && OperatorDecisions.Count == 0) return "";
        return "\n\nThe task_completion_goals block is the factory's task-local view of what remains to be demonstrated, not a second plan. " +
            "Keep all assigned goals in view after each repair. Use existing adequate implementation and tests where they prove the required behavior. " +
            "Test goals require suitable assertions and factory execution where configured; review goals require inspection; manual goals require the stated observation, not an invented test. " +
            "Planned examples and investigation evidence are not results. Panel criterion references are context only. " +
            "Operator decisions apply only as stated, latest applicable decision wins. Prior agent claims and historical check results do not prove this candidate. " +
            "The handoff requests evaluation; no additional status object is requested.\n<task_completion_goals>\n" +
            JsonSerializer.Serialize(this, Json) + "\n</task_completion_goals>\n";
    }
}
