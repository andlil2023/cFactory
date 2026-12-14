namespace CFactory.Core;

/// <summary>
/// Reads an immutable committed snapshot rather than the live worktree.
/// </summary>
public interface IWorkspaceCommittedSnapshot
{
    Task<string> DiffAtCommitAsync(Workspace workspace, string commit, CancellationToken ct);
    Task<IReadOnlyList<string>> ChangedFilesAtCommitAsync(Workspace workspace, string commit, CancellationToken ct);
}

/// <summary>Bind repair edits to the registered branch and an explicit, immutable parent commit.</summary>
public interface IWorkspaceRepairCommitter
{
    Task VerifyRepairHeadAsync(Workspace workspace, string parent, CancellationToken ct);
    Task<string> CommitRepairAsync(Workspace workspace, string parent, string message, CancellationToken ct);
}

public interface IWorkspaceCandidateValidator
{
    /// <summary>
    /// Throws <see cref="WorkspaceException"/> unless the registered worktree and branch have the exact
    /// recorded commit checked out and contain no staged, tracked or nonignored untracked changes.
    /// </summary>
    Task ValidateCandidateAsync(Workspace workspace, string commit, CancellationToken ct);
}
