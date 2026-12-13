namespace CFactory.Core;

/// <summary>Atomically append the repair task and its factory audit entry at most once per run.
/// The caller checks pilot configuration, cancellation and worktree identity; the store checks the
/// persisted run, candidate, completed task boundary and ordered command outcomes. A manual retry
/// is not an allocation. An AlreadyAllocated result never changes the run or its tasks.</summary>
public interface IAutomaticFinalSuiteRepairStore
{
    Task<AutomaticFinalSuiteRepairResult> AllocateAutomaticFinalSuiteRepairAsync(long runId, int plan,
        string candidateSha, long invocationId, int commandPosition, TaskDraft repair);
}

public enum AutomaticFinalSuiteRepairStatus { Allocated, AlreadyAllocated, InvalidSource }

public sealed record AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus Status, int? TaskNumber = null, long? ExecutionId = null);
