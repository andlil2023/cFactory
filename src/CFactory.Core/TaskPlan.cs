using System.Text.Json;

namespace CFactory.Core;

/// <summary>Reads the tasks of a plan from an agent's result, and makes the one task the factory uses when there are none.</summary>
public static class TaskPlan
{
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
        IReadOnlySet<string> mustCover, int limit, Func<string, string?> map)
    {
        if (tasks.ValueKind != JsonValueKind.Array) return null;
        var drafts = new List<TaskDraft>();
        foreach (var item in tasks.EnumerateArray())
        {
            if (ReadTask(item, criteriaIds, map) is not { } draft) return null;
            drafts.Add(draft);
        }
        if (drafts.Count == 0) return drafts;
        if (drafts.Count > limit) return null;

        var covered = new HashSet<string>(drafts.SelectMany(d => d.Criteria).Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        return mustCover.All(id => covered.Contains(id.Trim())) ? drafts : null;
    }

    private static TaskDraft? ReadTask(JsonElement item, IReadOnlyList<string> criteriaIds, Func<string, string?> map)
    {
        if (item.ValueKind != JsonValueKind.Object) return null;
        var title = Text(item, "title");
        if (string.IsNullOrWhiteSpace(title)) return null;

        var criteria = new List<string>();
        if (item.TryGetProperty("criteria", out var ids) && ids.ValueKind != JsonValueKind.Null)
        {
            if (ids.ValueKind != JsonValueKind.Array) return null;
            foreach (var id in ids.EnumerateArray())
            {
                if (id.ValueKind != JsonValueKind.String) return null;
                if (map(id.GetString()!.Trim()) is not { } mapped) return null;
                var known = criteriaIds.FirstOrDefault(c => string.Equals(c.Trim(), mapped.Trim(), StringComparison.OrdinalIgnoreCase));
                if (known is null) return null;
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
