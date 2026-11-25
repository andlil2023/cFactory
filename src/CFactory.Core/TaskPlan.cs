using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// Reads the tasks of a plan from an agent's result, makes the one task the factory uses when there are none, and
/// tells which tasks make up the current plan.
/// </summary>
public static class TaskPlan
{
    /// <summary>The Done tasks plus the Pending and Running tasks of the latest plan, in number order.</summary>
    public static IReadOnlyList<PlanTask> Current(IReadOnlyList<PlanTask> tasks)
    {
        var latest = tasks.Count == 0 ? 0 : tasks.Max(t => t.Plan);
        return [.. tasks
            .Where(t => t.State == TaskState.Done
                || (t.Plan == latest && t.State is TaskState.Pending or TaskState.Running))
            .OrderBy(t => t.Number)];
    }

    /// <summary>"Task 3 of 5 'Title'", position and size from the current plan with the task counted in.</summary>
    public static string Label(IReadOnlyList<PlanTask> tasks, PlanTask task)
    {
        // A failed task is no longer in the current plan: it is counted in where its number puts it.
        var plan = Current(tasks).Where(t => t.Number != task.Number).Append(task).OrderBy(t => t.Number).ToList();
        var position = plan.FindIndex(t => t.Number == task.Number) + 1;
        return $"Task {position} of {plan.Count} '{task.Title}'";
    }

    /// <summary>The one task the factory makes itself: the run's title, no description, every criterion, no areas.</summary>
    public static TaskDraft Single(string runTitle, IReadOnlyList<string> criteriaIds) => new(runTitle, "", [.. criteriaIds], []);

    /// <summary>
    /// Reads a "tasks" array (section 8.5, rules 2 to 4). Null when the tasks are not valid: an item without a title,
    /// an unknown criterion id, more than limit tasks, or a criterion in mustCover that no task covers.
    /// Ids are matched trimmed and case-insensitively and returned as written in criteriaIds.
    /// An empty array gives an empty list.
    /// </summary>
    public static IReadOnlyList<TaskDraft>? Read(JsonElement tasks, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> mustCover, int limit) =>
        Read(tasks, criteriaIds, mustCover, limit, id => id);

    /// <summary>As Read; map turns an id as written in the result into an id to match, or null when it names no one criterion.</summary>
    internal static IReadOnlyList<TaskDraft>? Read(JsonElement tasks, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> mustCover, int limit, Func<string, string?> map) =>
        Read(tasks, criteriaIds, mustCover, limit, map, out _);

    /// <summary>As Read; when the result is null, reason tells why the tasks are not valid.</summary>
    public static IReadOnlyList<TaskDraft>? Read(JsonElement tasks, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> mustCover, int limit, Func<string, string?> map, out string? reason)
    {
        reason = null;
        if (tasks.ValueKind != JsonValueKind.Array)
        {
            reason = "tasks is not an array";
            return null;
        }
        var drafts = new List<TaskDraft>();
        var number = 0;
        foreach (var item in tasks.EnumerateArray())
        {
            number++;
            if (ReadTask(item, criteriaIds, map, number, out reason) is not { } draft) return null;
            drafts.Add(draft);
        }
        if (drafts.Count == 0) return drafts;
        if (drafts.Count > limit)
        {
            reason = $"plan has {drafts.Count} tasks, more than maxTasks {limit}";
            return null;
        }

        var covered = new HashSet<string>(drafts.SelectMany(d => d.Criteria).Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        var uncovered = mustCover.Where(id => !covered.Contains(id.Trim())).ToList();
        if (uncovered.Count == 0) return drafts;
        reason = $"criterion {string.Join(", ", uncovered)} is not covered by any task";
        return null;
    }

    private static TaskDraft? ReadTask(JsonElement item, IReadOnlyList<string> criteriaIds, Func<string, string?> map,
        int number, out string? reason)
    {
        reason = null;
        if (item.ValueKind != JsonValueKind.Object)
        {
            reason = $"task {number} is not an object";
            return null;
        }
        var title = Text(item, "title");
        if (string.IsNullOrWhiteSpace(title))
        {
            reason = $"task {number} has no title";
            return null;
        }

        var criteria = new List<string>();
        if (item.TryGetProperty("criteria", out var ids) && ids.ValueKind != JsonValueKind.Null)
        {
            if (ids.ValueKind != JsonValueKind.Array)
            {
                reason = $"task {number} criteria is not an array";
                return null;
            }
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.String)
                {
                    reason = $"task {number} has a criterion id that is not text";
                    return null;
                }
                var written = id.GetString()!.Trim();
                if (map(written) is not { } mapped)
                {
                    reason = $"task {number} names unknown criterion {written}";
                    return null;
                }
                var known = criteriaIds.FirstOrDefault(c => string.Equals(c.Trim(), mapped.Trim(), StringComparison.OrdinalIgnoreCase));
                if (known is null)
                {
                    reason = $"task {number} names unknown criterion {written}";
                    return null;
                }
                if (!criteria.Contains(known)) criteria.Add(known);
            }
        }

        var areas = new List<string>();
        if (item.TryGetProperty("areas", out var paths) && paths.ValueKind == JsonValueKind.Array)
        {
            foreach (var path in paths.EnumerateArray())
            {
                if (path.ValueKind == JsonValueKind.String && path.GetString() is { } text && !string.IsNullOrWhiteSpace(text))
                    areas.Add(text);
            }
        }

        return new TaskDraft(title, Text(item, "description") ?? "", criteria, areas);
    }

    /// <summary>The member when it is a JSON string; null when it is missing or of another type.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
