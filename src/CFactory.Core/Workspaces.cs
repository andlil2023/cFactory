namespace CFactory.Core;

/// <param name="BaseCommit">The commit the worktree was cut from.</param>
public sealed record Workspace(string RepoPath, string Path, string Branch, string GitDir, string GitFileContent, string BaseCommit = "");

/// <summary>Diff from HEAD, plus (when supported) a tree snapshot and the diff from the last reviewed tree.</summary>
public sealed record ReviewDiff(string Full, string? Tree = null, string? Repair = null)
{
    /// <summary>
    /// Optional text line count for a repository-relative path in this exact post-image.
    /// Returns null when the path is missing, non-text or cannot be measured.
    /// </summary>
    public Func<string, CancellationToken, Task<int?>>? CountPostImageLinesAsync { get; init; }
}

public sealed class WorkspaceException(string message) : Exception(message);

public interface IWorkspaceProvider
{
    Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct);
    /// <summary>
    /// Takes over the worktree that an earlier <see cref="CreateAsync"/> made (a run that resumes after a factory restart).
    /// Throws <see cref="WorkspaceException"/> when it is no longer a registered worktree of the repository.
    /// </summary>
    Task<Workspace> OpenAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct) =>
        throw new WorkspaceException("this workspace provider cannot open an existing worktree.");
    /// <summary>
    /// Returns normally when the worktree is safe for git to act on; throws <see cref="WorkspaceException"/>
    /// ("workspace tampered: ...") when its <c>.git</c> file was changed or removed, or it holds a nested git
    /// repository or a directory link.
    /// </summary>
    Task VerifyAsync(Workspace workspace, CancellationToken ct);
    /// <summary>Whether <paramref name="commit"/> names a commit in the repository's local clone.</summary>
    Task<bool> CommitExistsAsync(string repoPath, string commit, CancellationToken ct) => Task.FromResult(true);
    /// <summary>Verifies the worktree first (see <see cref="VerifyAsync"/>).</summary>
    Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct);
    /// <summary>
    /// Optional net changed paths from <see cref="Workspace.BaseCommit"/> to the current worktree, including nonignored
    /// untracked files. Null means unavailable; an empty list means no changes. Implementations must not turn workspace
    /// verification failures or cancellation into an unavailable result. This is separate from task/commit status.
    /// </summary>
    Task<IReadOnlyList<string>?> ChangedFilesFromBaseAsync(Workspace workspace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<string>?>(null);
    }
    /// <summary>Verifies the worktree first (see <see cref="VerifyAsync"/>); returns the commit id.</summary>
    Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct);
    /// <summary>
    /// Lines added and removed by <paramref name="commitSha"/> (git numstat; binary files count 0).
    /// Null when the provider cannot count. Throws <see cref="WorkspaceException"/> when git fails.
    /// </summary>
    Task<(int Added, int Removed)?> CountLinesAsync(Workspace workspace, string commitSha, CancellationToken ct) =>
        Task.FromResult<(int Added, int Removed)?>(null);
    /// <summary>
    /// The worktree against the commit it was cut from, as a unified diff: tracked changes and untracked files.
    /// Empty when nothing changed. Verifies the worktree first (see <see cref="VerifyAsync"/>). Leaves the index and the files untouched.
    /// </summary>
    Task<string> DiffAsync(Workspace workspace, CancellationToken ct);
    async Task<ReviewDiff> ReviewDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        new(await DiffAsync(workspace, ct));
    /// <summary>
    /// An id of the worktree's current content (tracked changes and untracked files): equal ids mean equal content.
    /// Null when the provider cannot tell. Same checks and temporary index as <see cref="DiffAsync"/>.
    /// </summary>
    Task<string?> SnapshotAsync(Workspace workspace, CancellationToken ct) => Task.FromResult<string?>(null);
    /// <summary>
    /// The whole branch as a unified diff against <see cref="Workspace.BaseCommit"/>: every commit on the branch plus
    /// uncommitted and untracked files. Same checks and temporary index as <see cref="DiffAsync"/>.
    /// </summary>
    Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct);
    /// <summary>
    /// Puts the worktree back to its last commit: tracked changes are discarded and untracked files that are not ignored
    /// are removed. Commits and ignored files are untouched. Verifies the worktree first (see <see cref="VerifyAsync"/>).
    /// </summary>
    Task ResetAsync(Workspace workspace, CancellationToken ct);
    /// <summary>
    /// Removes the worktree at <paramref name="worktreePath"/>. When no registration matches that path and
    /// <paramref name="branch"/> is given, the single registration whose HEAD is on that branch is used.
    /// </summary>
    Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct);
}
