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
