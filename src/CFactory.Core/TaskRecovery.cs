namespace CFactory.Core;

/// <summary>Identity of a registered worktree at a point in time, not an authorization to skip checks.</summary>
public sealed record WorkspaceCheckpoint(string RepoPath, string WorktreePath, string GitDir, string Branch, string Head, string Tree, string Content = "");

/// <summary>A factory-recorded candidate; validation is still required before continuation.</summary>
public sealed record TaskCheckpoint(long RunId, int Plan, int TaskNumber, long ExecutionId,
    WorkspaceCheckpoint Workspace, string FailureKind, string? Diagnostic);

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
public enum TaskRecoveryMode { Clean, Resume }
public sealed record TaskRecoveryRequest(TaskRecoveryMode Mode, TaskRecoverySource Source, string? Model = null);
public sealed record TaskRecoveryHandoff(TaskCheckpoint Checkpoint, string? Note, string? Model = null);

/// <summary>Optional atomic completion and persisted replacement-task handoff capability.</summary>
public interface ITaskRecoveryFinalizationStore
{
    Task<Run> CompleteTaskRecoveryAsync(TaskRecoveryClaim claim, TaskRecoveryMode mode, string? note, string? model = null);
    Task<TaskRecoveryHandoff?> GetTaskRecoveryHandoffAsync(long runId, int taskNumber);
}

/// <summary>Optional capability for identifying and validating an in-place recovery checkpoint.</summary>
public interface IWorkspaceCheckpointProvider
{
    Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct);
    Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct);
}
