namespace CFactory.Core;

/// <summary>
/// Optional durable capability. Stores without this capability must leave final-review repair to a human.
/// Selection of actionable findings and construction of the repair payload belong to the caller.
/// </summary>
public interface IAutomaticFinalReviewRepairStore
{
    /// <summary>
    /// Atomically consumes the run's single automatic opportunity, records a SendBack with no new
    /// dismissals, and appends a Pending FixRound task. Returns false if already allocated, the run
    /// is not Running, the round is stale, or the maximum round has been reached. Does not queue
    /// the run or record a human intervention. Exceptions leave no partial allocation.
    /// </summary>
    Task<bool> TryAllocateAutomaticFinalReviewRepairAsync(long runId, int round, int maxReviewRounds,
        IReadOnlyList<string> selected, TaskDraft repair, string note);

    Task<AutomaticFinalReviewRepairAllocation?> GetAutomaticFinalReviewRepairAsync(long runId);
}

/// <summary>Durable link to the originating panel, ordinary send-back decision and repair task.</summary>
public sealed record AutomaticFinalReviewRepairAllocation(long RunId, int Round, int TaskNumber,
    long DecisionId, DateTimeOffset CreatedAt);

internal static class AutomaticFinalReviewRepair
{
    internal static TaskDraft BuildTask(int round, IReadOnlyList<string> selected, IEnumerable<string> findings,
        string checklist, IReadOnlyList<Review> reviews, Specification? specification)
    {
        var owners = selected.Select(ReviewItemRef.Parse).Where(r => r is not null)
            .Select(r => r!.ReviewId).ToHashSet();
        var feedback = reviews.Where(r => owners.Contains(r.Id))
            .Select(r => $"- [{r.Reviewer}] {r.Summary}");
        // Include full criterion details, not just IDs: an implementation must know what check proves the repair.
        var criteria = specification?.Criteria ?? [];
        var details = criteria.Select(c => $"- {c.Id}: {c.Text}\n  Check: {c.Check.ToString().ToLowerInvariant()}\n  How: {c.How}");
        var description = $"Automatic final-review repair from round {round}.\n" +
            "Repair the selected blocking items, then run normal verification and task review. " +
            "The final panel must judge the result; do not accept or dismiss findings yourself.\n\n" +
            "Selected references: " + string.Join(", ", selected) + "\n\n" +
            string.Join("\n", findings) + "\n\n## Repair checklist\n" + checklist +
            "\n\nReviewer feedback:\n" + string.Join("\n", feedback) +
            "\n\nAcceptance criteria:\n" + string.Join("\n", details);
        return new TaskDraft($"Automatic repair of review findings (round {round})", description,
            [.. criteria.Select(c => c.Id)], [], FixRound: round);
    }
}
