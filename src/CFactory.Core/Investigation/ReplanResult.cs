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
        IReadOnlyList<string>? replacedBlockedOn) =>
        Parse(finalText, criteriaIds, criteriaIds, coveredByDone, limit, dependencies, replacedBlockedOn, out _);

    /// <summary>
    /// As above. criteriaIds are every known criterion; only mustCover must be covered (manual criteria need no task).
    /// rejection says why the result is null; it is null when the result is readable.
    /// </summary>
    public static ReplanResult? Parse(string? finalText, IReadOnlyList<string> criteriaIds,
        IReadOnlyList<string> mustCover, IReadOnlySet<string> coveredByDone, int limit,
        IReadOnlyList<string>? dependencies, IReadOnlyList<string>? replacedBlockedOn, out string? rejection) =>
        Parse(finalText, criteriaIds, mustCover, coveredByDone, limit, dependencies, replacedBlockedOn, null, out rejection);

    internal static ReplanResult? Parse(string? finalText, IReadOnlyList<string> criteriaIds,
        IReadOnlyList<string> mustCover, IReadOnlySet<string> coveredByDone, int limit,
        IReadOnlyList<string>? dependencies, IReadOnlyList<string>? replacedBlockedOn, TaskRecoveryDecision? decision, out string? rejection)
    {
        rejection = null;
        using var document = FinalJson.LastObject(finalText);
        if (document is null) { rejection = "no JSON object found"; return null; }
        var root = document.RootElement;

        if (!root.TryGetProperty("solvable", out var solvableItem)
            || solvableItem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            rejection = "solvable is missing or not a boolean";
            return null;
        }
        var reason = root.TryGetProperty("reason", out var reasonItem) && reasonItem.ValueKind == JsonValueKind.String
            ? reasonItem.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(reason)) { rejection = "reason is missing or empty"; return null; }
        var met = ReadMet(root, criteriaIds, out rejection);
        if (met is null) return null;

        if (solvableItem.ValueKind == JsonValueKind.False)
        {
            if (decision is not null && met.Count > 0) { rejection = "an operator decision cannot mark criteria met"; return null; }
            return new ReplanResult(false, reason, [], met);
        }

        // Missing tasks are an empty list. Coverage is checked below, across the Done tasks, the new tasks and met.
        IReadOnlyList<TaskDraft>? tasks = [];
        if (root.TryGetProperty("tasks", out var taskItems) && taskItems.ValueKind != JsonValueKind.Null)
        {
            tasks = TaskPlan.Read(taskItems, criteriaIds, new HashSet<string>(), limit, id => id, dependencies, out var planReason);
            if (tasks is null) { rejection = $"task plan not valid: {planReason}"; return null; }
        }
        var kept = new HashSet<string>(tasks.Where(t => t.BlockedOn is not null).Select(t => t.BlockedOn!), StringComparer.OrdinalIgnoreCase);
        if (replacedBlockedOn?.Where(d => !kept.Contains(d)).ToList() is { Count: > 0 } dropped)
        {
            rejection = $"blocked dependency dropped: {string.Join(", ", dropped)}";
            return null;
        }

        var covered = new HashSet<string>(coveredByDone.Select(c => c.Trim()), StringComparer.OrdinalIgnoreCase);
        covered.UnionWith(tasks.SelectMany(t => t.Criteria).Select(c => c.Trim()));
        covered.UnionWith(met.Select(c => c.Trim()));
        var missing = mustCover.Where(id => !covered.Contains(id.Trim())).ToList();
        if (missing.Count > 0)
        {
            rejection = $"criteria not covered: {string.Join(", ", missing)}";
            return null;
        }
        if (decision is not null)
        {
            if (decision.Trigger == RecoveryTrigger.OverlappingCriteria && decision.Overlap.Any(id => tasks.Count(t => t.Criteria.Contains(id)) != 1))
            {
                rejection = "give each overlapping criterion one replacement owner";
                return null;
            }
            if (met.Except(mustCover).Any() || decision.Blockers.Any(b => met.Contains(b.Finding.Criterion ?? "")))
            {
                rejection = "manual obligations and open blockers cannot be marked met";
                return null;
            }
            if (decision.Blockers.Length > 0 && (!root.TryGetProperty("planChange", out var change) ||
                change.ValueKind != JsonValueKind.String || change.GetString() is not ("ownership" or "ordering" or "scope" or "prerequisite")))
            {
                rejection = "identify the concrete planChange and explain it in reason";
                return null;
            }
            var unassigned = decision.Blockers.ToDictionary(b => b.Id);
            var drafts = tasks.ToArray();
            for (var i = 0; i < drafts.Length; i++)
            {
                if (!taskItems[i].TryGetProperty("blockerIds", out var ids)) continue;
                if (ids.ValueKind != JsonValueKind.Array) { rejection = "blockerIds must be an array"; return null; }
                var assigned = new List<AssignedBlocker>();
                foreach (var id in ids.EnumerateArray())
                {
                    if (id.ValueKind != JsonValueKind.String || !unassigned.Remove(id.GetString()!, out var blocker))
                    {
                        rejection = "unknown or multiply assigned blocker ID";
                        return null;
                    }
                    if (blocker.Finding.Criterion is { } ac && criteriaIds.Contains(ac) && !drafts[i].Criteria.Contains(ac))
                    {
                        rejection = $"owner of {blocker.Id} must cover {ac}";
                        return null;
                    }
                    assigned.Add(blocker);
                }
                drafts[i] = drafts[i] with { AssignedBlockers = assigned };
            }
            if (unassigned.Count > 0) { rejection = "unassigned blockers: " + string.Join(", ", unassigned.Keys); return null; }
            tasks = drafts;
        }
        return new ReplanResult(true, reason, tasks, met);
    }

    /// <summary>
    /// The ids in "met", matched trimmed and case-insensitively and returned as written in criteriaIds; missing gives
    /// an empty list. Null when it is not a list of strings or names a criterion that does not exist.
    /// </summary>
    private static List<string>? ReadMet(JsonElement root, IReadOnlyList<string> criteriaIds, out string? rejection)
    {
        rejection = null;
        var met = new List<string>();
        if (!root.TryGetProperty("met", out var items) || items.ValueKind == JsonValueKind.Null) return met;
        if (items.ValueKind != JsonValueKind.Array) { rejection = "met is not a list of strings"; return null; }
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) { rejection = "met is not a list of strings"; return null; }
            var id = item.GetString()!.Trim();
            var known = criteriaIds.FirstOrDefault(c => string.Equals(c.Trim(), id, StringComparison.OrdinalIgnoreCase));
            if (known is null) { rejection = $"met names an unknown criterion: {id}"; return null; }
            if (!met.Contains(known)) met.Add(known);
        }
        return met;
    }
}
