namespace CFactory.Core;

/// <summary>Identity of a registered worktree at a point in time, not an authorization to skip checks.</summary>
public sealed record WorkspaceCheckpoint(string RepoPath, string WorktreePath, string GitDir, string Branch, string Head, string Tree, string Content = "");

/// <summary>Optional capability for identifying and validating an in-place recovery checkpoint.</summary>
public interface IWorkspaceCheckpointProvider
{
    Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct);
    Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct);
}
