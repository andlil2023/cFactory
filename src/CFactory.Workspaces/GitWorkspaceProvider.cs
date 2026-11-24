using System.Collections.Concurrent;
using CFactory.Core;

namespace CFactory.Workspaces;

/// <summary>
/// Git worktrees for agent runs, made and managed with the git CLI. An agent with file-write tools works in the
/// worktree unattended, so nothing in it is trusted: every command runs with hooks pointed at an empty folder the
/// factory created, and every command in a worktree names the repository explicitly (<c>--git-dir</c> /
/// <c>--work-tree</c>) instead of letting git follow the worktree's <c>.git</c> file.
/// </summary>
public sealed class GitWorkspaceProvider(string gitPath = "git") : IWorkspaceProvider
{
    /// <summary>An empty folder used as <c>core.hooksPath</c>, so no hook from anywhere runs.</summary>
    private const string NoHooksFolder = "cfactory-no-hooks";

    private readonly GitProcess git = new(gitPath);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> repoLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);

        using var _ = await LockRepoAsync(repoPath, ct);

        var repoOptions = await RepoOptionsAsync(repoPath, ct);

        var baseCommit = await git.RunAsync(null, repoOptions, ["rev-parse", "--verify", "--quiet", baseBranch + "^{commit}"], ct);
        if (baseCommit.ExitCode != 0)
            throw new WorkspaceException($"Base branch '{baseBranch}' was not found in '{repoPath}'.");

        if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            throw new WorkspaceException($"Worktree folder '{worktreePath}' already exists.");

        var branchRef = await git.RunAsync(null, repoOptions, ["show-ref", "--verify", "--quiet", "refs/heads/" + branch], ct);
        if (branchRef.ExitCode == 0)
            throw new WorkspaceException($"Branch '{branch}' already exists in '{repoPath}'.");

        await git.RunCheckedAsync(null, repoOptions, ["worktree", "add", "-b", branch, worktreePath, baseBranch], ct);

        // The .git file was written by git a moment ago and nothing else has run in the folder yet: this is the
        // only time it is followed. Its content is kept so that a later change to it can be detected.
        var gitDir = Path.GetFullPath(
            (await git.RunCheckedAsync(null, ["-C", worktreePath], ["rev-parse", "--absolute-git-dir"], ct)).Trim());
        var gitFileContent = await File.ReadAllTextAsync(GitFilePath(worktreePath), ct);
        Directory.CreateDirectory(Path.Combine(gitDir, NoHooksFolder));

        return new Workspace(repoPath, worktreePath, branch, gitDir, gitFileContent);
    }

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        var output = await RunInWorktreeAsync(workspace, ["status", "--porcelain=v1", "-z", "--untracked-files=all"], ct);
        return ParseStatus(output);
    }

    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        if (!GitFileIsUnchanged(workspace))
            throw new WorkspaceException("workspace tampered: the worktree's .git file was changed.");

        await RunInWorktreeAsync(workspace, ["add", "-A"], ct);

        string[] stagedCheck = ["diff", "--cached", "--quiet"];
        var staged = await git.RunAsync(workspace.Path, WorktreeOptions(workspace), stagedCheck, ct);
        if (staged.ExitCode == 0) throw new WorkspaceException("nothing to commit.");
        if (staged.ExitCode != 1) throw GitProcess.Failure(stagedCheck, staged);

        await RunInWorktreeAsync(workspace, ["commit", "--no-verify", "-m", message], ct);
        return (await RunInWorktreeAsync(workspace, ["rev-parse", "HEAD"], ct)).Trim();
    }

    public async Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);

        using var _ = await LockRepoAsync(repoPath, ct);

        var repoOptions = await RepoOptionsAsync(repoPath, ct);
        if (Directory.Exists(worktreePath))
            await git.RunCheckedAsync(null, repoOptions, ["worktree", "remove", "--force", worktreePath], ct);
        await git.RunCheckedAsync(null, repoOptions, ["worktree", "prune"], ct);
    }

    /// <summary>
    /// Checks that <paramref name="repoPath"/> is a git repository and returns the options for a command run in it:
    /// <c>-C &lt;repoPath&gt;</c> with hooks disabled through an empty folder inside the repository's git dir.
    /// </summary>
    private async Task<string[]> RepoOptionsAsync(string repoPath, CancellationToken ct)
    {
        var notARepository = new WorkspaceException($"'{repoPath}' is not a git repository.");
        if (!Directory.Exists(repoPath)) throw notARepository;

        var probe = await git.RunAsync(null, ["-C", repoPath], ["rev-parse", "--git-dir"], ct);
        if (probe.ExitCode != 0) throw notARepository;

        var noHooks = Path.Combine(Path.GetFullPath(probe.Stdout.Trim(), repoPath), NoHooksFolder);
        Directory.CreateDirectory(noHooks);
        return ["-C", repoPath, "-c", "core.hooksPath=" + noHooks];
    }

    /// <summary>
    /// The repository and work tree are named explicitly: the worktree's <c>.git</c> file, which the agent could
    /// have rewritten, never decides where git acts. Hooks point at the factory's empty folder.
    /// </summary>
    private static string[] WorktreeOptions(Workspace workspace) =>
    [
        "--git-dir=" + workspace.GitDir,
        "--work-tree=" + workspace.Path,
        "-c", "core.hooksPath=" + Path.Combine(workspace.GitDir, NoHooksFolder),
    ];

    private Task<string> RunInWorktreeAsync(Workspace workspace, IReadOnlyList<string> command, CancellationToken ct) =>
        git.RunCheckedAsync(workspace.Path, WorktreeOptions(workspace), command, ct);

    private static string GitFilePath(string worktreePath) => Path.Combine(worktreePath, ".git");

    private static bool GitFileIsUnchanged(Workspace workspace)
    {
        var path = GitFilePath(workspace.Path);
        if (!File.Exists(path)) return false; // missing, or replaced by a folder
        try
        {
            return File.ReadAllText(path) == workspace.GitFileContent;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Parses <c>status --porcelain=v1 -z</c>: entries are <c>XY path</c>, NUL-terminated; a rename or copy is
    /// followed by one more entry with the old path, which is skipped.
    /// </summary>
    private static List<string> ParseStatus(string output)
    {
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var entries = output.Split('\0');
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            if (entry.Length < 4) continue;
            paths.Add(entry[3..].Replace('\\', '/'));
            if (entry[0] is 'R' or 'C') i++;
        }
        return [.. paths];
    }

    private async Task<IDisposable> LockRepoAsync(string repoPath, CancellationToken ct)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        var semaphore = repoLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await semaphore.WaitAsync(ct);
        return new Releaser(semaphore);
    }

    private sealed class Releaser(SemaphoreSlim semaphore) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) semaphore.Release();
        }
    }
}
