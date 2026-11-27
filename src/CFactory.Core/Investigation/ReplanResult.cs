using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// The re-planner's answer: whether a new plan for the rest of the work can succeed, why, the new tasks and the
/// criteria the committed code already meets. Tasks is empty when the answer is not solvable.
/// </summary>
public sealed record ReplanResult(bool Solvable, string Reason, IReadOnlyList<TaskDraft> Tasks, IReadOnlyList<string> Met)
{
    /// <summary>
    /// Null when unreadable (section 8.8, step 5). coveredByDone are the criteria the Done tasks cover; a criterion
    /// counts as covered when it is there, in a new task or in met.
    /// </summary>
    public static ReplanResult? Parse(string? finalText, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> coveredByDone, int limit) =>
        Parse(finalText, criteriaIds, coveredByDone, limit, null, null);

    /// <summary>
    /// As above, with the names of the repository's external dependencies and the dependencies of the Blocked tasks the
    /// new plan replaces. A new plan follows the blockedOn rules of TaskPlan.Read, and is unreadable when it leaves out
    /// a dependency a replaced Blocked task waited for: a re-plan cannot unblock a task.
    /// </summary>
    public static ReplanResult? Parse(string? finalText, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> coveredByDone, int limit, IReadOnlyList<string>? dependencies,
        IReadOnlyList<string>? replacedBlockedOn)
    {
        using var document = FinalJson.LastObject(finalText);
        if (document is null) return null;
        var root = document.RootElement;

        if (!root.TryGetProperty("solvable", out var solvableItem)
            || solvableItem.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        var reason = root.TryGetProperty("reason", out var reasonItem) && reasonItem.ValueKind == JsonValueKind.String
            ? reasonItem.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(reason)) return null;
        if (ReadMet(root, criteriaIds) is not { } met) return null;

        if (solvableItem.ValueKind == JsonValueKind.False) return new ReplanResult(false, reason, [], met);

        // Missing tasks are an empty list. Coverage is checked below, across the Done tasks, the new tasks and met.
        IReadOnlyList<TaskDraft>? tasks = [];
        if (root.TryGetProperty("tasks", out var taskItems) && taskItems.ValueKind != JsonValueKind.Null)
            tasks = TaskPlan.Read(taskItems, criteriaIds, new HashSet<string>(), limit, id => id, dependencies, out _);
        if (tasks is null) return null;
        var kept = new HashSet<string>(tasks.Where(t => t.BlockedOn is not null).Select(t => t.BlockedOn!), StringComparer.OrdinalIgnoreCase);
        if (replacedBlockedOn?.Any(d => !kept.Contains(d)) == true) return null;

        var covered = new HashSet<string>(coveredByDone.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        covered.UnionWith(tasks.SelectMany(t => t.Criteria).Select(c => c.Trim()));
        covered.UnionWith(met.Select(c => c.Trim()));
        return criteriaIds.All(id => covered.Contains(id.Trim())) ? new ReplanResult(true, reason, tasks, met) : null;
    }

    /// <summary>
    /// The ids in "met", matched trimmed and case-insensitively and returned as written in criteriaIds; missing gives
    /// an empty list. Null when it is not a list of strings or names a criterion that does not exist.
    /// </summary>
    private static List<string>? ReadMet(JsonElement root, IReadOnlyList<string> criteriaIds)
    {
        var met = new List<string>();
        if (!root.TryGetProperty("met", out var items) || items.ValueKind == JsonValueKind.Null) return met;
        if (items.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            var id = item.GetString()!.Trim();
            var known = criteriaIds.FirstOrDefault(c => string.Equals(c.Trim(), id, StringComparison.OrdinalIgnoreCase));
            if (known is null) return null;
            if (!met.Contains(known)) met.Add(known);
        }
        return met;
    }
}
