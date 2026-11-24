namespace CFactory.Core;

public sealed record Workspace(string RepoPath, string Path, string Branch, string GitDir, string GitFileContent);

public sealed class WorkspaceException(string message) : Exception(message);

public interface IWorkspaceProvider
{
    Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct);
    Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct);
    /// <summary>Returns the commit id.</summary>
    Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct);
    Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct);
}
