namespace CFactory.Core;

/// <summary>
/// Validates that a registered workspace is still the clean committed candidate recorded by the factory.
/// Implementations must reject unknown identity or cleanliness rather than treating it as a pass.
/// This capability is separate from the live worktree status and checkpoint APIs.
/// </summary>
public interface IWorkspaceCommittedSnapshot
{
    Task<string> DiffAtCommitAsync(Workspace workspace, string commit, CancellationToken ct);
    Task<IReadOnlyList<string>> ChangedFilesAtCommitAsync(Workspace workspace, string commit, CancellationToken ct);
}

public interface IWorkspaceCandidateValidator
{
    /// <summary>
    /// Throws <see cref="WorkspaceException"/> unless the registered worktree and branch have the exact
    /// recorded commit checked out and contain no staged, tracked or nonignored untracked changes.
    /// </summary>
    Task ValidateCandidateAsync(Workspace workspace, string commit, CancellationToken ct);
}
