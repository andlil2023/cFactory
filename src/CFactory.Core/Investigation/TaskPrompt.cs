using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CFactory.Core;

/// <summary>How the plan, the task and the latest re-plan appear in the prompts of the implementer and the reviewer.</summary>
public static class TaskPrompt
{
    private const int ShortCommit = 7;

    // The same encoder as the specification block; the closing tags are escaped by hand below.
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The current plan's ownership assignments and states, with completed commits for the implementer.</summary>
    public static string PlanBlock(TaskScope scope) => Block("plan", JsonSerializer.Serialize(
        scope.Plan.Select(t => Entry(t, scope, includeCommit: true)), Indented));

    /// <summary>The plan for a task reviewer, including descriptions to distinguish deferred work from regressions.</summary>
    public static string ReviewPlanBlock(TaskScope scope) => Block("plan", JsonSerializer.Serialize(
        scope.Plan.Select(t => Entry(t, scope, includeCommit: false)), Indented));

    /// <summary>The &lt;task&gt; block: the task in scope with its position in the plan.</summary>
    public static string TaskBlock(TaskScope scope) => Block("task", JsonSerializer.Serialize(new
    {
        number = scope.Task.Number,
        position = scope.Position,
        of = scope.Size,
        title = scope.Task.Title,
        description = scope.Task.Description,
        criteria = scope.Task.Criteria,
        areas = scope.Task.Areas,
        // Storage-only source SHA and assembly-qualified proof obligations are not worker diagnostics.
        evidence = AutomaticRepairBudget.ForWorker(scope.Task),
        assignedBlockers = scope.Task.AssignedBlockers,
    }, Indented));

    /// <summary>
    /// The &lt;replan&gt; block: the title of the task that failed, the re-planner's reason and the criteria already met.
    /// Empty when the scope has no re-plan.
    /// </summary>
    public static string ReplanBlock(TaskScope scope)
    {
        if (scope.Replan is not { } replan) return "";
        var failed = scope.FailedTaskTitle
            ?? scope.Plan.FirstOrDefault(t => t.Number == replan.FailedTask)?.Title
            ?? $"task {replan.FailedTask}";
        return Block("replan", JsonSerializer.Serialize(new
        {
            failedTask = failed,
            reason = replan.Reason,
            met = replan.Met,
        }, Indented));
    }

    private static string StateOf(PlanTask task, TaskScope scope) =>
        task.Number == scope.Task.Number ? "current" : task.State == TaskState.Done ? "done" : "pending";

    private static string? CommitOf(PlanTask task, TaskScope scope) =>
        task.Number != scope.Task.Number && task.State == TaskState.Done && task.CommitSha is { } sha
            ? sha[..Math.Min(ShortCommit, sha.Length)]
            : null;

    // A closing tag inside the JSON is escaped like the specification's; the stored data is never changed.
    private static string Block(string name, string json)
    {
        var nl = Environment.NewLine;
        var escaped = json.Replace($"</{name}>", $@"<\/{name}>", StringComparison.Ordinal);
        // Plan values precede other prompt blocks; no tag in them may become a delimiter.
        // Preserve the established spelling of the escaped closing plan tag.
        if (name == "plan")
            escaped = escaped.Replace("<", @"\u003c", StringComparison.Ordinal)
                .Replace(@"\u003c\/plan>", @"<\/plan>", StringComparison.Ordinal);
        return $"<{name}>{nl}{escaped}{nl}</{name}>";
    }

    private static PlanEntry Entry(PlanTask task, TaskScope scope, bool includeCommit) =>
        new(task.Number, task.Title, task.Description, task.Criteria, task.Areas, StateOf(task, scope),
            includeCommit ? CommitOf(task, scope) : null,
            task.AlreadySatisfied is null ? null : "already-satisfied (independently reviewed; no commit)");

    private sealed record PlanEntry(int Number, string Title, string Description, IReadOnlyList<string> Criteria,
        IReadOnlyList<string> Areas, string State,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Commit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Outcome);
}
