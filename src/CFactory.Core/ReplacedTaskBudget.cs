namespace CFactory.Core;

/// <summary>Budget for task rows retired in this run, not the number of drafts or planner executions.</summary>
internal static class ReplacedTaskBudget
{
    // ReplacePendingTasksAsync retires every Pending or Blocked row, but not the failed task.
    internal static string? ForReplan(IReadOnlyList<PlanTask> tasks, int limit)
    {
        var used = tasks.Count(t => t.State == TaskState.Replaced);
        if (used >= limit) return $"Replacement budget exhausted: {used} already replaced (maxReplacedTasksPerRun {limit}).";
        return WouldExceed(used, tasks.Count(t => t.State is TaskState.Pending or TaskState.Blocked), limit);
    }

    // Both retry writers replace every Pending row plus the remaining unfinished rows of the latest plan.
    // Call only for a retry that will write replacements, before touching the worktree.
    internal static void RequireRetryFits(IReadOnlyList<PlanTask> tasks, int latestPlan, int limit)
    {
        var used = tasks.Count(t => t.State == TaskState.Replaced);
        var retiring = tasks.Count(t => t.State == TaskState.Pending ||
            (t.Plan == latestPlan && t.State is not (TaskState.Done or TaskState.Replaced)));
        if (WouldExceed(used, retiring, limit) is { } refusal) throw new ProceedRefusedException(refusal);
    }

    private static string? WouldExceed(int used, int retiring, int limit) => retiring > limit - used
        ? $"Replacement budget: {used} already replaced; replacing {retiring} more would exceed maxReplacedTasksPerRun {limit}."
        : null;
}
