namespace CFactory.Core;

/// <summary>Identity of a registered worktree at a point in time, not an authorization to skip checks.</summary>
public sealed record WorkspaceCheckpoint(string RepoPath, string WorktreePath, string GitDir, string Branch, string Head, string Tree, string Content = "");

/// <summary>A factory-recorded candidate; validation is still required before continuation.</summary>
public sealed record TaskCheckpoint(long RunId, int Plan, int TaskNumber, long ExecutionId,
    WorkspaceCheckpoint Workspace, string FailureKind, string? Diagnostic)
{
    public const string HandoffKind = "handoff-correction-exhausted";

    internal bool HeadMismatch(Run run, Workspace workspace) =>
        string.IsNullOrEmpty(Workspace.Head) ||
        !Workspace.Head.Equals(run.CommitSha ?? workspace.BaseCommit, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Optional durable storage for task-scoped checkpoint candidates.</summary>
public interface ITaskRecoveryStore
{
    Task SaveTaskCheckpointAsync(TaskCheckpoint checkpoint);
    Task<TaskCheckpoint?> GetTaskCheckpointAsync(long runId, int plan, int taskNumber, long executionId);
}

/// <summary>Identifies one failed execution and the owner of its durable reservation.</summary>
public sealed record TaskRecoveryClaim(long RunId, int Plan, int TaskNumber, long ExecutionId, string Owner);

/// <summary>Optional reservation capability; acquisition does not modify the workspace or schedule work.</summary>
public interface ITaskRecoveryClaimStore
{
    Task<TaskRecoveryClaim?> TryClaimTaskRecoveryAsync(long runId, int plan, int taskNumber, long executionId);
    Task<bool> ReleaseTaskRecoveryClaimAsync(TaskRecoveryClaim claim);
}

/// <summary>The failed attempt named by an operator; stale choices must never act on another failure.</summary>
public sealed record TaskRecoverySource(int Plan, int TaskNumber, long ExecutionId);
public enum TaskRecoveryMode { Clean, Resume, Handoff }
public sealed record TaskRecoveryRequest(TaskRecoveryMode Mode, TaskRecoverySource Source, string? Model = null,
    bool ExplicitMode = true);
public sealed record TaskRecoveryHandoff(TaskCheckpoint Checkpoint, string? Note, string? Model = null);

/// <summary>Optional atomic completion and persisted replacement-task handoff capability.</summary>
public interface ITaskRecoveryFinalizationStore
{
    Task<Run> CompleteTaskRecoveryAsync(TaskRecoveryClaim claim, TaskRecoveryMode mode, string? note, string? model = null);
    Task<TaskRecoveryHandoff?> GetTaskRecoveryHandoffAsync(long runId, int taskNumber);
}

/// <summary>A one-shot reservation, distinct from the original implementation's correction allowance.</summary>
public interface IHandoffRecoveryStore
{
    /// <summary>A completed selection still owns the original plan on post-commit panel resume.</summary>
    Task<(bool Selected, int? PendingTask)> HandoffRecoveryStateAsync(long runId);
    Task<bool> TryReserveHandoffAsync(long runId, int taskNumber, long sourceExecutionId);
}

/// <summary>Optional capability for identifying and validating an in-place recovery checkpoint.</summary>
public interface IWorkspaceCheckpointProvider
{
    Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct);
    Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct);
    /// <summary>Commit only the validated tree, on the recorded parent and branch.</summary>
    Task<string> CommitCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, string message, CancellationToken ct);
}
