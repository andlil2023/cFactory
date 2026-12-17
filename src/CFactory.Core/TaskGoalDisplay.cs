namespace CFactory.Core;

/// <summary>Assigned obligations only. This is not a readiness or review verdict.</summary>
public sealed record TaskGoalDisplay(long? SpecificationExecution, IReadOnlyList<TaskGoalCriterion> Criteria)
{
    public static TaskGoalDisplay? From(PlanTask task, Specification? specification)
    {
        if (task.Evidence?.IsFinalCommandRepair == true) return null;
        var assigned = TaskCompletionGoals.AssignedCriteria(task, specification);
        return new(specification?.ExecutionId, task.Criteria.Select(id =>
        {
            var matches = assigned.Where(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToArray();
            // Missing or ambiguous authority is unknown, never silently replaced by a model claim.
            return matches.Length == 1
                ? new TaskGoalCriterion(id, matches[0].Text, matches[0].Check.ToString(), matches[0].How)
                : new TaskGoalCriterion(id, null, null, null);
        }).ToArray());
    }
}

public sealed record TaskGoalCriterion(string Id, string? Text, string? Check, string? How);
