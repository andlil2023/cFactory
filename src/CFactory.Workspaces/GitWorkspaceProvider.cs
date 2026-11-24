using System.Collections.Concurrent;
using CFactory.Core;

namespace CFactory.Workspaces;

/// <summary>
/// Git worktrees for agent runs, made and managed with the git CLI. An agent with file-write tools works in the
/// worktree unattended, so nothing in it is trusted: every command runs with hooks pointed at an empty folder the
/// factory created, and every command in a worktree names the repository explicitly (<c>--git-dir</c> /
/// <c>--work-tree</c>) instead of letting git follow the worktree's <c>.git</c> file.
/// </summary>
/// <remarks>
/// In-tree files git reads for the commands run here (status, add, diff, commit, rev-parse), and why each is safe:
/// <list type="bullet">
/// <item><c>.git</c> (the worktree's own file): never used to locate the repository (<c>--git-dir</c> /
/// <c>--work-tree</c> are explicit); a commit is refused if it differs from what git wrote at create time.</item>
/// <item>A nested <c>.git</c> file or folder anywhere below the root: a repository the agent made. Its config could
/// name commands (<c>core.fsmonitor</c>, ...) and a <c>.git</c> file could point at another repository. Git is never
/// allowed to descend into one: <c>diff.ignoreSubmodules=all</c>, <c>status --ignore-submodules=all</c>,
/// <c>core.fsmonitor=false</c> and <c>submodule.recurse=false</c> stop the child <c>git status</c> git would spawn in a
/// gitlink, and a commit is refused before <c>add -A</c> if any nested <c>.git</c> exists, or after it if the index
/// gained a gitlink (mode 160000) HEAD did not have.</item>
/// <item><c>.gitmodules</c>: read only by submodule commands, which are never run; <c>submodule.recurse=false</c>
/// keeps other commands from turning to them.</item>
/// <item><c>.gitattributes</c>: can name filter, diff and merge drivers, but a driver only runs when its command is
/// defined in git config, which the agent cannot write. Known limit: a driver the developer configured globally
/// still runs; for example <c>filter.lfs</c> runs git-lfs, which also reads the in-tree <c>.lfsconfig</c>.</item>
/// <item><c>.gitignore</c>: only decides which files are reported or staged; it names no commands.</item>
/// <item>In-tree hook folders (a relative <c>core.hooksPath</c> such as <c>.githooks</c>): every command, including
/// the repository-level <c>worktree add</c>, sets <c>core.hooksPath</c> to an empty folder in a git dir.</item>
/// </list>
/// </remarks>
public sealed class GitWorkspaceProvider(string gitPath = "git") : IWorkspaceProvider
{
    /// <summary>An empty folder used as <c>core.hooksPath</c>, so no hook from anywhere runs.</summary>
    private const string NoHooksFolder = "cfactory-no-hooks";

    private const string GitlinkMode = "160000";

    private readonly GitProcess git = new(gitPath);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> repoLocks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);

        using var _ = await LockRepoAsync(repoPath, ct);

        var (repoGitDir, _) = await ProbeRepositoryAsync(repoPath, ct);
        var repoOptions = RepoOptions(repoPath, repoGitDir);

        var baseCommit = await git.RunAsync(null, repoOptions,
            ["rev-parse", "--verify", "--quiet", "--end-of-options", baseBranch + "^{commit}"], ct);
        if (baseCommit.ExitCode != 0)
            throw new WorkspaceException($"Base branch '{baseBranch}' was not found in '{repoPath}'.");

        if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            throw new WorkspaceException($"Worktree folder '{worktreePath}' already exists.");

        var branchRef = await git.RunAsync(null, repoOptions,
            ["show-ref", "--verify", "--quiet", "--end-of-options", "refs/heads/" + branch], ct);
        if (branchRef.ExitCode == 0)
            throw new WorkspaceException($"Branch '{branch}' already exists in '{repoPath}'.");

        // Locked, so that no prune (the developer's, or git gc's) drops the registration of a run whose .git file
        // the agent deleted.
        await git.RunCheckedAsync(null, repoOptions,
            ["worktree", "add", "--lock", "--reason", "cfactory run", "-b", branch, "--end-of-options", worktreePath, baseBranch], ct);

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

        var output = await RunInWorktreeAsync(workspace,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=all"], ct);
        return ParseStatus(output);
    }

    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        if (!GitFileIsUnchanged(workspace))
            throw new WorkspaceException("workspace tampered: the worktree's .git file was changed.");
        if (FindNestedGitEntry(workspace.Path) is { } nested)
            throw NestedRepository(nested);

        await RunInWorktreeAsync(workspace, ["add", "-A"], ct);

        if (await FindNewGitlinkAsync(workspace, ct) is { } gitlink)
        {
            await RunInWorktreeAsync(workspace, ["reset", "--quiet"], ct);
            throw NestedRepository(gitlink);
        }

        string[] stagedCheck = ["diff", "--cached", "--quiet"];
        var staged = await git.RunAsync(workspace.Path, WorktreeOptions(workspace), stagedCheck, ct);
        if (staged.ExitCode == 0) throw new WorkspaceException("nothing to commit.");
        if (staged.ExitCode != 1) throw GitProcess.Failure(stagedCheck, staged);

        await RunInWorktreeAsync(workspace, ["commit", "--no-verify", "-m", message], ct);
        return (await RunInWorktreeAsync(workspace, ["rev-parse", "HEAD"], ct)).Trim();
    }

    /// <summary>
    /// Deletes the worktree folder and that worktree's own registration, and nothing else: no <c>worktree prune</c>
    /// (it would drop every registration whose folder or <c>.git</c> file is missing, including other runs'), and no
    /// git command looks inside the folder (its <c>.git</c> file may have been rewritten).
    /// </summary>
    public async Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));

        using var _ = await LockRepoAsync(repoPath, ct);

        var (_, commonDir) = await ProbeRepositoryAsync(repoPath, ct);
        var registration = FindRegistration(commonDir, worktreePath);
        if (registration is null)
        {
            if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
                throw new WorkspaceException($"'{worktreePath}' is not a worktree of '{repoPath}'.");
            return;
        }

        DeleteFolder(worktreePath);
        DeleteFolder(registration);
    }

    /// <summary>Checks that <paramref name="repoPath"/> is a git repository; returns its git dir and common git dir.</summary>
    private async Task<(string GitDir, string CommonDir)> ProbeRepositoryAsync(string repoPath, CancellationToken ct)
    {
        var notARepository = new WorkspaceException($"'{repoPath}' is not a git repository.");
        if (!Directory.Exists(repoPath)) throw notARepository;

        var probe = await git.RunAsync(null, ["-C", repoPath], ["rev-parse", "--git-dir", "--git-common-dir"], ct);
        var lines = probe.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (probe.ExitCode != 0 || lines.Length != 2) throw notARepository;

        return (Path.GetFullPath(lines[0], repoPath), Path.GetFullPath(lines[1], repoPath));
    }

    /// <summary>
    /// Options for a command run in the repository itself: <c>-C &lt;repoPath&gt;</c>, with hooks disabled through an
    /// empty folder inside the repository's git dir (<c>worktree add</c> would otherwise run <c>post-checkout</c>).
    /// </summary>
    private static string[] RepoOptions(string repoPath, string repoGitDir)
    {
        var noHooks = Path.Combine(repoGitDir, NoHooksFolder);
        Directory.CreateDirectory(noHooks);
        return ["-C", repoPath, "-c", "core.hooksPath=" + noHooks];
    }

    /// <summary>
    /// The repository and work tree are named explicitly: the worktree's <c>.git</c> file, which the agent could
    /// have rewritten, never decides where git acts. Hooks point at the factory's empty folder, and git never
    /// descends into a nested repository (see the remarks on this class).
    /// </summary>
    private static string[] WorktreeOptions(Workspace workspace) =>
    [
        "--git-dir=" + workspace.GitDir,
        "--work-tree=" + workspace.Path,
        "-c", "core.hooksPath=" + Path.Combine(workspace.GitDir, NoHooksFolder),
        "-c", "diff.ignoreSubmodules=all",
        "-c", "core.fsmonitor=false",
        "-c", "submodule.recurse=false",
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

    private static WorkspaceException NestedRepository(string relativePath) =>
        new($"workspace tampered: a nested git repository was found at '{relativePath}'.");

    /// <summary>
    /// Any <c>.git</c> file or folder, in any letter case and including hidden ones, below the worktree root (the
    /// root's own <c>.git</c> file is checked separately). Returns its path relative to the root, with forward slashes.
    /// </summary>
    private static string? FindNestedGitEntry(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive,
            MatchType = MatchType.Simple,
        };
        var rootDir = Path.TrimEndingDirectorySeparator(root);
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(rootDir, ".git", options))
            {
                if (string.Equals(Path.GetDirectoryName(entry), rootDir, StringComparison.OrdinalIgnoreCase)) continue;
                return Path.GetRelativePath(rootDir, entry).Replace('\\', '/');
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceException($"could not inspect the worktree '{root}': {ex.Message}");
        }
    }

    /// <summary>A gitlink (mode 160000) in the index that HEAD does not have, or null.</summary>
    private async Task<string?> FindNewGitlinkAsync(Workspace workspace, CancellationToken ct)
    {
        // ls-files --stage: "<mode> <object> <stage>\t<path>"; ls-tree -r: "<mode> <type> <object>\t<path>".
        var staged = Gitlinks(await RunInWorktreeAsync(workspace, ["ls-files", "--stage", "-z"], ct));
        if (staged.Count == 0) return null;
        var committed = Gitlinks(await RunInWorktreeAsync(workspace, ["ls-tree", "-r", "-z", "HEAD"], ct));
        return staged.FirstOrDefault(path => !committed.Contains(path));

        static HashSet<string> Gitlinks(string output) =>
            output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Where(entry => entry.StartsWith(GitlinkMode + " ", StringComparison.Ordinal) && entry.Contains('\t'))
                .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
                .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// The admin folder (<c>&lt;common git dir&gt;/worktrees/&lt;id&gt;</c>) of the worktree registered at
    /// <paramref name="worktreePath"/>, read from the registrations' own <c>gitdir</c> files, or null.
    /// </summary>
    private static string? FindRegistration(string commonDir, string worktreePath)
    {
        var worktrees = Path.Combine(commonDir, "worktrees");
        if (!Directory.Exists(worktrees)) return null;

        foreach (var adminDir in Directory.EnumerateDirectories(worktrees))
        {
            var gitdirFile = Path.Combine(adminDir, "gitdir");
            if (!File.Exists(gitdirFile)) continue;
            var registeredGitFile = File.ReadAllText(gitdirFile).Trim();
            if (registeredGitFile.Length == 0) continue;
            var registeredPath = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.GetDirectoryName(Path.GetFullPath(registeredGitFile))!));
            if (string.Equals(registeredPath, worktreePath, StringComparison.OrdinalIgnoreCase)) return adminDir;
        }
        return null;
    }

    /// <summary>
    /// Deletes a folder that may hold read-only files (git makes object files read-only). Links inside it are deleted
    /// as links and never followed.
    /// </summary>
    private static void DeleteFolder(string path)
    {
        var folder = new DirectoryInfo(path);
        if (!folder.Exists) return;
        try
        {
            ClearReadOnly(folder);
            folder.Delete(recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceException($"could not delete '{path}': {ex.Message}");
        }

        static void ClearReadOnly(DirectoryInfo directory)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly)) entry.Attributes &= ~FileAttributes.ReadOnly;
                if (entry is DirectoryInfo subdirectory) ClearReadOnly(subdirectory);
            }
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
