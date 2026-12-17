using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// Reads the tasks of a plan from an agent's result, makes the one task the factory uses when there are none, and
/// tells which tasks make up the current plan.
/// </summary>
public static class TaskPlan
{
    /// <summary>The Done tasks plus the Pending, Running and Blocked tasks of the latest plan, in number order.</summary>
    public static IReadOnlyList<PlanTask> Current(IReadOnlyList<PlanTask> tasks)
    {
        var latest = tasks.Count == 0 ? 0 : tasks.Max(t => t.Plan);
        return [.. tasks
            .Where(t => t.State == TaskState.Done
                || (t.Plan == latest && t.State is TaskState.Pending or TaskState.Running or TaskState.Blocked))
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
        IReadOnlySet<string> mustCover, int limit, Func<string, string?> map, out string? reason) =>
        Read(tasks, criteriaIds, mustCover, limit, map, null, out reason);

    /// <summary>
    /// As Read, with the names of the repository's external dependencies (null or empty: none). A task's blockedOn is
    /// matched case-insensitively and kept as the configured name; an unknown name, and an unblocked task after a
    /// blocked one, make the tasks not valid. A blank blockedReason is null.
    /// </summary>
    public static IReadOnlyList<TaskDraft>? Read(JsonElement tasks, IReadOnlyList<string> criteriaIds,
        IReadOnlySet<string> mustCover, int limit, Func<string, string?> map, IReadOnlyList<string>? dependencies,
        out string? reason)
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
            if (ReadTask(item, criteriaIds, map, dependencies ?? [], number, out reason) is not { } draft) return null;
            drafts.Add(draft);
        }
        var firstBlocked = drafts.FindIndex(d => d.BlockedOn is not null);
        if (firstBlocked >= 0)
        {
            var unblocked = drafts.FindIndex(firstBlocked, d => d.BlockedOn is null);
            if (unblocked >= 0)
            {
                reason = $"task {unblocked + 1} '{drafts[unblocked].Title}' is not blocked but comes after task " +
                    $"{firstBlocked + 1} '{drafts[firstBlocked].Title}', which is blocked; blocked tasks must come last";
                return null;
            }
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
        IReadOnlyList<string> dependencies, int number, out string? reason)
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

        TaskEvidence? evidence = null;
        if (TryEvidenceProperty(item, "evidence", out var example) && example.ValueKind != JsonValueKind.Null)
        {
            if (example.ValueKind != JsonValueKind.Object ||
                EvidenceText(example, "criterion") is not { } criterion || string.IsNullOrWhiteSpace(criterion) ||
                EvidenceText(example, "condition") is not { } condition || string.IsNullOrWhiteSpace(condition) ||
                EvidenceText(example, "expected") is not { } expected || string.IsNullOrWhiteSpace(expected))
            {
                reason = $"task {number} has malformed evidence (criterion, condition and expected must be nonblank text)";
                return null;
            }
            var mapped = map(criterion.Trim());
            var known = mapped is null ? null : criteriaIds.FirstOrDefault(c =>
                string.Equals(c.Trim(), mapped.Trim(), StringComparison.OrdinalIgnoreCase));
            if (known is null || !criteria.Contains(known))
            {
                reason = $"task {number} evidence names criterion {criterion.Trim()} not assigned to that task";
                return null;
            }
            evidence = new TaskEvidence(known, condition, expected);
            if (TryEvidenceProperty(example, "fixtureFiles", out var files))
            {
                var fixtures = new List<string>();
                if (files.ValueKind != JsonValueKind.Array || files.GetArrayLength() > 32 ||
                    !files.EnumerateArray().All(item => TryFixturePath(item, fixtures)))
                {
                    reason = $"task {number} evidence fixtureFiles must be at most 32 repository-relative file paths";
                    return null;
                }
                evidence = evidence with { FixtureFiles = fixtures };
            }
            if (TryEvidenceProperty(example, "requiredCases", out var cases))
            {
                var parsed = new List<SelectedTest>();
                if (cases.ValueKind != JsonValueKind.Array || cases.GetArrayLength() > 32 ||
                    !cases.EnumerateArray().All(item => TryRequiredCase(item, parsed)))
                {
                    reason = $"task {number} evidence requiredCases must contain at most 32 distinct project/method/caseName requests";
                    return null;
                }
                evidence = evidence with { RequiredCases = parsed };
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

        string? blockedOn = null;
        string? blockedReason = null;
        if (Text(item, "blockedOn") is { } blockedName && !string.IsNullOrWhiteSpace(blockedName))
        {
            blockedOn = dependencies.FirstOrDefault(d => string.Equals(d.Trim(), blockedName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (blockedOn is null)
            {
                reason = dependencies.Count == 0
                    ? $"task {number} '{title}' is blocked on {blockedName.Trim()}, but the repository has no external dependencies"
                    : $"task {number} '{title}' is blocked on unknown external dependency {blockedName.Trim()}";
                return null;
            }
            var why = Text(item, "blockedReason");
            blockedReason = string.IsNullOrWhiteSpace(why) ? null : why;
        }

        return new TaskDraft(title, Text(item, "description") ?? "", criteria, areas,
            BlockedOn: blockedOn, BlockedReason: blockedReason, Evidence: evidence);
    }

    private static bool TryRequiredCase(JsonElement item, List<SelectedTest> cases)
    {
        if (item.ValueKind != JsonValueKind.Object || !TryEvidenceProperty(item, "project", out var project)) return false;
        var paths = new List<string>();
        if (!TryFixturePath(project, paths) || !paths[0].EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
            EvidenceText(item, "method") is not { Length: > 0 and <= 512 } method ||
            method.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || !method.Contains('.')) return false;
        var name = EvidenceText(item, "caseName");
        if (TryEvidenceProperty(item, "caseName", out _) &&
            (string.IsNullOrWhiteSpace(name) || name.Length > 1500 || name.Any(char.IsControl))) return false;
        var request = new SelectedTest(paths[0], method, name);
        if (cases.Contains(request)) return false;
        cases.Add(request);
        return true;
    }

    private static bool TryFixturePath(JsonElement item, List<string> paths)
    {
        string? path;
        try { path = item.ValueKind == JsonValueKind.String ? item.GetString() : null; }
        catch (InvalidOperationException) { return false; }
        if (string.IsNullOrWhiteSpace(path) || path.Length > 512 || path.Any(char.IsControl) ||
            path.IndexOfAny([':', '\\', '*', '?']) >= 0 || path.Split('/').Any(s => s is "" or "." or "..")) return false;
        paths.Add(path);
        return true;
    }

    // Skip undecodable unknown property names, preserving the usual last-property-wins behavior.
    private static bool TryEvidenceProperty(JsonElement element, string name, out JsonElement value)
    {
        value = default;
        var found = false;
        foreach (var property in element.EnumerateObject())
        {
            try
            {
                if (!property.NameEquals(name)) continue;
                value = property.Value;
                found = true;
            }
            catch (InvalidOperationException) { /* An unknown, undecodable name. */ }
        }
        return found;
    }

    // A JSON string can contain an unpaired surrogate, which GetString cannot decode.
    private static string? EvidenceText(JsonElement element, string name)
    {
        try
        {
            return TryEvidenceProperty(element, name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The member when it is a JSON string; null when it is missing or of another type.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
