using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>A presentation-only view of current work. No activity is inferred from historical output.</summary>
public sealed record RunProgress(string State, IReadOnlyList<RunProgressActivity> Activities)
{
    public static RunProgress From(RunDto run, RunDetailDto? detail, DateTimeOffset now)
    {
        if (run.State != "Running") return new(RunFormat.StateLabel(run.State), []);
        if (detail is null || detail.Run.Id != run.Id || detail.Run.State != run.State
            || detail.Run.ExecutionCount != run.ExecutionCount
            || detail.Run.FinishedExecutionCount != run.FinishedExecutionCount)
            return new("Current activity unavailable", []);

        var tasks = detail.Tasks ?? [];
        // Match TaskPlan.Current without coupling the dashboard to the pipeline implementation.
        var latest = tasks.Count == 0 ? 0 : tasks.Max(t => t.Plan);
        var plan = tasks.Where(t => t.State == "Done"
            || (t.Plan == latest && t.State is "Pending" or "Running" or "Blocked"))
            .OrderBy(t => t.Number).ToList();
        var active = detail.Executions.Where(e => e.RunId == run.Id && e.State == "Running" && e.FinishedAt is null)
            .OrderBy(e => e.StartedAt).ThenBy(e => e.Id).ToList();
        var activities = active
            // A review check is a separate execution inside the still-open implement execution.
            .Where(e => e.Stage != "implement" || !active.Any(r => r.Stage == "review"
                && r.Task == e.Task && r.Attempt == e.Attempt && r.StartedAt >= e.StartedAt))
            .Select(e =>
            {
                var index = e.Task is { } number ? plan.FindIndex(t => t.Number == number) : -1;
                var task = e.Task is { } n ? tasks.FirstOrDefault(t => t.Number == n) : null;
                return new RunProgressActivity(e.Id, Activity(e), task?.Title,
                    index >= 0 ? index + 1 : null, index >= 0 ? plan.Count : null,
                    e.Attempt, e.StartedAt == default || e.StartedAt > now ? null : RunFormat.Duration(e, now));
            }).ToList();
        return new(activities.Count == 0 ? "Current activity unavailable" : "Running", activities);
    }

    private static string Activity(ExecutionDto execution) => execution.Stage switch
    {
        // This lifetime includes the agent and its checks; it is not all coding time.
        "implement" => "Implementation / checks",
        "review" => execution.Task is null ? "Review" : "Task review",
        "investigate" => "Investigation",
        "final-review" => "Final review",
        _ when execution.Stage.StartsWith("review:", StringComparison.Ordinal) => "Final review",
        _ => string.IsNullOrWhiteSpace(execution.Stage) ? "Current activity unavailable" : execution.Stage,
    };
}

public sealed record RunProgressActivity(long ExecutionId, string Activity, string? TaskTitle,
    int? TaskPosition, int? TaskTotal, int Attempt, string? ExecutionElapsed);
