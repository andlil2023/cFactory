using System.Text.Json;

namespace CFactory.Core;

/// <summary>
/// Notes the operator gave when retrying a run or sending a review back. A note that revises how a criterion is read
/// was once visible only in the retried task's description: the final panel then judged the original criterion and
/// sent back what the operator had already decided (run 116). These notes apply to the whole run.
/// </summary>
internal static class OperatorDecisions
{
    private static readonly string[] Kinds = ["retry", "fix"];

    internal static async Task<IReadOnlyList<Intervention>> RecordsAsync(IRunStore store, long runId) =>
        [.. (await store.ListInterventionsAsync(runId))
            .Where(i => Kinds.Contains(i.Kind, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(i.Note))];

    internal static async Task<IReadOnlyList<string>> ListAsync(IRunStore store, long runId) =>
        [.. (await RecordsAsync(store, runId)).Select(i => i.Note!.Trim())];

    /// <summary>Review prompt text; empty when the operator decided nothing.</summary>
    internal static string ReviewSection(IReadOnlyList<string> notes) => notes.Count == 0 ? "" :
        "\n\nThe operator_decisions block holds what the operator decided during this run, oldest first. " +
        "The decisions are binding on how the PBI and its criteria are read. Where a decision narrows or revises a criterion, " +
        "or accepts a stated limit, judge the change against the criterion as decided. " +
        "Do not report a must finding, or judge a criterion unmet, only because the change does what a decision allows " +
        "or leaves out what a decision declines. A later decision overrides an earlier one. " +
        "A decision waives nothing that it does not state.\n" +
        // Default JSON escaping keeps a note from closing the block.
        ReviewPrompt.Block("operator_decisions", JsonSerializer.Serialize(notes), "\n");

    /// <summary>Text for a repair task's description, read by both the implementer and the task reviewer.</summary>
    internal static string TaskSection(IReadOnlyList<string> notes) => notes.Count == 0 ? "" :
        "\n\nOperator decisions, oldest first. They are binding. Do not implement what a decision declines; " +
        "explain instead which decision covers the item, and the panel judges again.\n" +
        string.Join("\n", notes.Select(n => $"- {n}"));
}
