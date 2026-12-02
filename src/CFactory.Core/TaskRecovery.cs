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

/// <summary>Optional capability for identifying and validating an in-place recovery checkpoint.</summary>
public interface IWorkspaceCheckpointProvider
{
    Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct);
    Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct);
}
