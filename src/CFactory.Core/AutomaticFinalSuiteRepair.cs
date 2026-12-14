namespace CFactory.Core;

/// <summary>Atomically append the repair task and its factory audit entry at most once per run.
/// The caller checks pilot configuration, cancellation and worktree identity; the store checks the
/// persisted run, candidate, completed task boundary and ordered command outcomes. A manual retry
/// is not an allocation. An AlreadyAllocated result never changes the run or its tasks.</summary>
public interface IAutomaticFinalSuiteRepairStore
{
    const string Stage = "automatic-final-suite-repair";
    Task<AutomaticFinalSuiteRepairResult> AllocateAutomaticFinalSuiteRepairAsync(long runId, int plan,
        string candidateSha, long invocationId, int commandPosition, TaskDraft repair, CancellationToken ct = default);
}

// Created only on the command-return path; never inferred from an exception string or a previous run attempt.
internal sealed record FailedFinalCommand(int Plan, string Sha, long Execution, long Invocation, int Position,
    IReadOnlyList<string> FailedTests, string? TrxMethod, bool NamesRetained);

public enum AutomaticFinalSuiteRepairStatus { Allocated, AlreadyAllocated, InvalidSource }

public sealed record AutomaticFinalSuiteRepairResult(AutomaticFinalSuiteRepairStatus Status, int? TaskNumber = null, long? ExecutionId = null);
