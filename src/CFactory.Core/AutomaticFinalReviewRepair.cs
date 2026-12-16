namespace CFactory.Core;

/// <summary>
/// Optional durable capability. Stores without this capability must leave final-review repair to a human.
/// Selection of actionable findings and construction of the repair payload belong to the caller.
/// </summary>
public interface IAutomaticFinalReviewRepairStore
{
    /// <summary>
    /// Atomically consumes the run's single automatic opportunity, records a SendBack with no new
    /// dismissals, and appends the Pending FixRound tasks in order. Returns false if already allocated, the run
    /// is not Running, the round is stale, or the maximum round has been reached. Does not queue
    /// the run or record a human intervention. Exceptions leave no partial allocation.
    /// </summary>
    Task<bool> TryAllocateAutomaticFinalReviewRepairAsync(long runId, int round, int maxReviewRounds,
        IReadOnlyList<string> selected, IReadOnlyList<TaskDraft> repairs, string note);

    Task<AutomaticFinalReviewRepairAllocation?> GetAutomaticFinalReviewRepairAsync(long runId);
}

/// <summary>Durable link to the originating panel, ordinary send-back decision and first repair task.</summary>
public sealed record AutomaticFinalReviewRepairAllocation(long RunId, int Round, int TaskNumber,
    long DecisionId, DateTimeOffset CreatedAt);

internal static class AutomaticFinalReviewRepair
{
    /// <summary>
    /// One task per decision rule, and one for the findings without a rule. A single task for a whole panel
    /// gave one implementer six unrelated blockers and four attempts (run 116). Criterion verdicts without a
    /// finding of their own are context for every task: the panel judges them again after the repairs.
    /// </summary>
    internal static IReadOnlyList<TaskDraft> BuildTasks(int round, IReadOnlyList<FinalReviewRepairChecklist.Item> items,
        IReadOnlyList<Review> reviews, Specification? specification, IReadOnlyList<string> operatorDecisions)
    {
        static bool IsVerdict(FinalReviewRepairChecklist.Item item) =>
            ReviewItemRef.Parse(item.Reference)?.Kind == ReviewItemKind.Criterion;
        var parts = new List<IReadOnlyList<FinalReviewRepairChecklist.Item>>();
        var loose = new List<FinalReviewRepairChecklist.Item>();
        var verdicts = new List<FinalReviewRepairChecklist.Item>();
        foreach (var group in FinalReviewRepairChecklist.GroupSelected(items))
        {
            if (group.Members.All(IsVerdict)) verdicts.AddRange(group.Members);
            else if (group.DecisionRule is null) loose.AddRange(group.Members);
            else parts.Add(group.Members);
        }
        if (loose.Count > 0) parts.Add(loose);
        if (parts.Count == 0)
        {
            parts.Add(verdicts);
            verdicts = [];
        }

        // Include full criterion details, not just IDs: an implementation must know what check proves the repair.
        var criteria = specification?.Criteria ?? [];
        var details = criteria.Select(c => $"- {c.Id}: {c.Text}\n  Check: {c.Check.ToString().ToLowerInvariant()}\n  How: {c.How}");
        var drafts = new List<TaskDraft>();
        for (var i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            var split = parts.Count > 1;
            var owners = part.Concat(verdicts).Select(item => ReviewItemRef.Parse(item.Reference)).Where(r => r is not null)
                .Select(r => r!.ReviewId).ToHashSet();
            var feedback = reviews.Where(r => owners.Contains(r.Id)).Select(r => $"- [{r.Reviewer}] {r.Summary}");
            var description = $"Automatic final-review repair from round {round}{(split ? $", part {i + 1} of {parts.Count}" : "")}.\n" +
                "Repair the selected blocking items, then run normal verification and task review. " +
                "The final panel must judge the result; do not accept or dismiss findings yourself.\n" +
                (split ? "This task covers only the items below. The other items of the round have their own tasks; leave them alone here.\n" : "") +
                "\nSelected references: " + string.Join(", ", part.Select(item => item.Reference)) +
                "\n\n## Repair checklist\n" + FinalReviewRepairChecklist.Render(part) +
                (verdicts.Count == 0 ? "" :
                    "\n\n## Unmet criteria\nThe panel reported these criteria as unmet. They are context for the checklist above; " +
                    "the panel judges them again after all repairs.\n" + FinalReviewRepairChecklist.Render(verdicts)) +
                "\n\nReviewer feedback:\n" + string.Join("\n", feedback) +
                OperatorDecisions.TaskSection(operatorDecisions) +
                "\n\nAcceptance criteria:\n" + string.Join("\n", details);
            drafts.Add(new TaskDraft(
                $"Automatic repair of review findings (round {round}{(split ? $", part {i + 1} of {parts.Count}" : "")})",
                description, [.. criteria.Select(c => c.Id)], [], FixRound: round));
        }
        return drafts;
    }
}
