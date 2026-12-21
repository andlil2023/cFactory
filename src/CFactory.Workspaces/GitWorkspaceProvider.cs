using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Text;
using CFactory.Core;

namespace CFactory.Workspaces;

/// <summary>
/// Git worktrees for agent runs, made and managed with the git CLI. An agent with file-write tools works in the
/// worktree unattended, so nothing in it is trusted: every command runs with hooks pointed at an empty folder the
/// factory created, and every command in a worktree names the repository explicitly (<c>--git-dir</c> /
/// <c>--work-tree</c>) instead of letting git follow the worktree's <c>.git</c> file.
/// </summary>
/// <remarks>
/// In-tree files git reads for the commands run here (status, add, diff, commit, rev-parse, read-tree, reset, clean), and why each is safe:
/// <list type="bullet">
/// <item><c>.git</c> (the worktree's own file): never used to locate the repository (<c>--git-dir</c> /
/// <c>--work-tree</c> are explicit); <c>VerifyAsync</c>, <c>ChangedFilesAsync</c>, <c>DiffAsync</c> and a commit are refused
/// if it differs from what git wrote at create time (the scheduler verifies before every agent attempt).</item>
/// <item>A nested <c>.git</c> file or folder anywhere below the root: a repository the agent made. Its config could
/// name commands (<c>core.fsmonitor</c>, ...) and a <c>.git</c> file could point at another repository. Git is never
/// allowed to descend into one: <c>diff.ignoreSubmodules=all</c>, <c>status --ignore-submodules=all</c>,
/// <c>core.fsmonitor=false</c> and <c>submodule.recurse=false</c> stop the child <c>git status</c> git would spawn in a
/// gitlink. <c>VerifyAsync</c>, <c>ChangedFilesAsync</c>, <c>DiffAsync</c> and a commit are refused before git runs
/// if any nested <c>.git</c> exists, and a commit and <c>DiffAsync</c> are also refused after <c>add -A</c> if the
/// index they staged into (the real one, or the diff's temporary one) gained a gitlink (mode 160000) HEAD did not
/// have.</item>
/// <item>Directory links (junctions): Git for Windows follows them in <c>status</c> and <c>add -A</c>, so
/// <c>VerifyAsync</c>, <c>ChangedFilesAsync</c>, <c>DiffAsync</c> and a commit are refused if the worktree holds any; the factory's own
/// scans and deletes never follow them.</item>
/// <item><c>.gitmodules</c>: read only by submodule commands, which are never run; <c>submodule.recurse=false</c>
/// keeps other commands from turning to them.</item>
/// <item><c>.gitattributes</c>: can name filter, diff and merge drivers, but a driver only runs when its command is
/// defined in git config, which the agent cannot write. Known limit: a driver the developer configured globally
/// still runs; for example <c>filter.lfs</c> runs git-lfs, which also reads the in-tree <c>.lfsconfig</c>. This
/// applies to the <c>add -A</c> of a commit and of <c>DiffAsync</c> (a globally configured clean filter runs). The
/// exception is the diff itself: <c>DiffAsync</c> runs <c>diff</c> with <c>--no-ext-diff --no-textconv</c>, so no
/// external diff program (<c>diff.external</c>) and no text-conversion program (<c>diff.&lt;driver&gt;.textconv</c>)
/// runs, whoever configured it.</item>
/// <item>The temporary index of <c>DiffAsync</c>: staging the untracked files for the diff must not touch the
/// worktree's real index, so <c>read-tree HEAD</c>, <c>add -A</c>, the gitlink check and <c>diff --cached</c> run
/// with <c>GIT_INDEX_FILE</c> set, for those commands only, to a new file named <c>cfactory-diff-index-&lt;guid&gt;</c> directly in the worktree's own git
/// dir (<c>Workspace.GitDir</c>), outside the worktree folder and so outside what the agent writes to. The file is
/// deleted in a <c>finally</c>, whatever the outcome, and the repository lock is held throughout. The routing query
/// uses the same isolation, but reseeds tracking from a copy of the real index without cached stat data and removes
/// its temporary index and lock. Its cached name-only comparison includes recorded gitlinks without reading
/// submodule worktrees.</item>
/// <item><c>.gitignore</c>: only decides which files are reported or staged; it names no commands.</item>
/// <item>In-tree hook folders (a relative <c>core.hooksPath</c> such as <c>.githooks</c>): every command, including
/// the repository-level <c>worktree add</c>, sets <c>core.hooksPath</c> to an empty folder in a git dir.</item>
/// </list>
/// </remarks>
public sealed class GitWorkspaceProvider(string gitPath = "git") : IWorkspaceProvider, IFreshOriginWorkspaceProvider, ILocalBranchWorkspaceProvider, IWorkspaceDeliveryHistory,
    IWorkspaceCheckpointProvider, IWorkspaceCandidateValidator, IWorkspaceCommittedSnapshot, IWorkspaceRepairCommitter
{
    /// <summary>An empty folder used as <c>core.hooksPath</c>, so no hook from anywhere runs.</summary>
    private const string NoHooksFolder = "cfactory-no-hooks";

    private const string GitlinkMode = "160000";

    private readonly GitProcess git = new(gitPath);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> repoLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, RepositorySettings> repositorySettings = new(StringComparer.OrdinalIgnoreCase);
    // The last candidate proved clean per worktree git dir. A later validation of the same commit skips git only when
    // the index bytes, the listing and every tracked file's bytes are unchanged.
    private readonly ConcurrentDictionary<string, ValidatedCandidate> validatedCandidates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How many git processes this provider has started; lets tests measure git process cost.</summary>
    internal long GitProcessesStarted => git.Started;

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

        return await AddWorktreeAsync(repoPath, repoOptions, worktreePath, branch, baseBranch, baseCommit.Stdout.Trim(), ct);
    }

    public async Task<Workspace> CreateFromLocalBranchAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);
        using var held = await LockRepoAsync(repoPath, ct);
        var (repoGitDir, _) = await ProbeRepositoryAsync(repoPath, ct);
        string[] options = [.. RepoOptions(repoPath, repoGitDir), "--no-replace-objects", "--no-lazy-fetch"];
        var tip = await git.RunAsync(null, options, ["show-ref", "--verify", "--hash", "--end-of-options", $"refs/heads/{baseBranch}"], ct);
        if (tip.ExitCode != 0)
            throw new WorkspaceException($"Local branch '{baseBranch}' was not found. Check the localOnly repository's baseBranch.");
        var sha = tip.Stdout.Trim();
        return await AddWorktreeAsync(repoPath, options, worktreePath, branch, sha, sha, ct);
    }

    public async Task<Workspace> CreateFromOriginAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);

        using var _ = await LockRepoAsync(repoPath, ct);

        var (repoGitDir, _) = await ProbeRepositoryAsync(repoPath, ct);
        string[] repoOptions = [.. RepoOptions(repoPath, repoGitDir), "--no-replace-objects"];
        var baseCommit = await FetchOriginCommitAsync(repoOptions, baseBranch, ct);
        return await AddWorktreeAsync(repoPath, repoOptions, worktreePath, branch, baseCommit, baseCommit, ct);
    }

    private async Task<string> FetchOriginCommitAsync(string[] repoOptions, string baseBranch, CancellationToken ct)
    {
        var name = await git.RunAsync(null, repoOptions, ["check-ref-format", "--branch", baseBranch], ct);
        // Reject revision syntax such as @{-1}, which --branch can expand to a valid local branch name.
        if (name.ExitCode != 0 || name.Stdout.TrimEnd('\r', '\n') != baseBranch)
            throw new WorkspaceException($"Cannot fetch branch '{baseBranch}' from origin: check the configured baseBranch name.");

        // A bare fetch argument `origin` also works as a filesystem path; require a named remote with a URL.
        var origin = await git.RunAsync(null, repoOptions, ["config", "--get-all", "remote.origin.url"], ct);
        if (origin.ExitCode != 0 || string.IsNullOrWhiteSpace(origin.Stdout.Split('\n', 2)[0]))
            throw new WorkspaceException($"Cannot fetch branch '{baseBranch}': configure the target repository's origin remote with a fetch URL.");

        // Do not share FETCH_HEAD or rely on a remote-tracking ref: another process can fetch in this clone.
        // An empty refmap disables even configured mappings that target local branches.
        var fetchedRef = "refs/cfactory/fetch/" + Guid.NewGuid().ToString("N");
        var remoteHead = "refs/heads/" + baseBranch;
        try
        {
            // Even a fully qualified source can be expanded by Git if the exact ref is missing.
            // Exclude the prefixed refname expansions and the special refs/remotes/<name>/HEAD expansion
            // in this fetch, so only the exact advertised head can populate the temporary ref.
            await git.RunCheckedAsync(null, repoOptions,
                ["fetch", "--no-tags", "--no-prune", "--no-prune-tags", "--no-recurse-submodules", "--no-auto-maintenance",
                 "--no-write-fetch-head", "--refmap=", "origin", $"{remoteHead}:{fetchedRef}",
                 $"^refs/*{remoteHead}", $"^refs/remotes/{remoteHead}/HEAD"], ct);
            return (await git.RunCheckedAsync(null, repoOptions,
                ["rev-parse", "--verify", "--end-of-options", fetchedRef + "^{commit}"], ct)).Trim();
        }
        catch (WorkspaceException)
        {
            // Transport diagnostics may contain a credential-bearing URL. Do not propagate them.
            throw new WorkspaceException($"Cannot fetch branch '{baseBranch}' from origin. Check that the branch exists and that the target repository's origin URL, connectivity, and credentials are valid.");
        }
        finally
        {
            // A cancelled or failed fetch may already have written the ref. Clean it before creating any workspace.
            try
            {
                await git.RunCheckedAsync(null, repoOptions, ["update-ref", "--no-deref", "-d", fetchedRef], CancellationToken.None);
            }
            catch (WorkspaceException)
            {
                throw new WorkspaceException($"Cannot prepare branch '{baseBranch}' from origin: could not remove temporary ref '{fetchedRef}'. Check repository permissions and ref locks.");
            }
        }
    }

    private async Task<Workspace> AddWorktreeAsync(string repoPath, string[] repoOptions, string worktreePath,
        string branch, string startPoint, string baseCommit, CancellationToken ct)
    {
        if (Directory.Exists(worktreePath) || File.Exists(worktreePath))
            throw new WorkspaceException($"Worktree folder '{worktreePath}' already exists.");

        var branchRef = await git.RunAsync(null, repoOptions,
            ["show-ref", "--verify", "--quiet", "--end-of-options", "refs/heads/" + branch], ct);
        if (branchRef.ExitCode == 0)
            throw new WorkspaceException($"Branch '{branch}' already exists in '{repoPath}'.");

        // Locked, so that no prune (the developer's, or git gc's) drops the registration of a run whose .git file
        // the agent deleted.
        await git.RunCheckedAsync(null, repoOptions,
            ["worktree", "add", "--lock", "--reason", "cfactory run", "-b", branch, "--end-of-options", worktreePath, startPoint], ct);

        // The .git file was written by git a moment ago and nothing else has run in the folder yet: this is the
        // only time it is followed. Its content is kept so that a later change to it can be detected.
        var gitDir = Path.GetFullPath(
            (await git.RunCheckedAsync(null, ["-C", worktreePath], ["rev-parse", "--absolute-git-dir"], ct)).Trim());
        var gitFileContent = await File.ReadAllTextAsync(GitFilePath(worktreePath), ct);
        Directory.CreateDirectory(Path.Combine(gitDir, NoHooksFolder));

        return new Workspace(repoPath, worktreePath, branch, gitDir, gitFileContent, baseCommit);
    }

    public Task<Workspace> OpenAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct) =>
        OpenCoreAsync(repoPath, baseBranch, worktreePath, branch, useRecordedBase: false, ct);

    public Task<Workspace> OpenAtBaseAsync(string repoPath, string baseCommit, string worktreePath, string branch, CancellationToken ct) =>
        OpenCoreAsync(repoPath, baseCommit, worktreePath, branch, useRecordedBase: true, ct);

    private async Task<Workspace> OpenCoreAsync(string repoPath, string baseRef, string worktreePath, string branch,
        bool useRecordedBase, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.GetFullPath(worktreePath);

        using var _ = await LockRepoAsync(repoPath, ct);

        var (repoGitDir, commonDir) = await ProbeRepositoryAsync(repoPath, ct);
        var repoOptions = RepoOptions(repoPath, repoGitDir);

        // The registration is the repository's own record: the worktree's .git file must name it, and is read, not followed.
        var registration = FindRegistration(commonDir, Path.TrimEndingDirectorySeparator(worktreePath))
            ?? throw new WorkspaceException($"'{worktreePath}' is not a worktree of '{repoPath}'.");
        if (!GitFilePointsAt(worktreePath, registration))
            throw new WorkspaceException($"workspace tampered: the .git file of '{worktreePath}' does not name its registration.");

        var gitFileContent = await File.ReadAllTextAsync(GitFilePath(worktreePath), ct);
        var baseCommit = baseRef;
        if (!useRecordedBase)
        {
            var mergeBase = await git.RunAsync(null, repoOptions,
                ["merge-base", "--end-of-options", baseRef, "refs/heads/" + branch], ct);
            baseCommit = mergeBase.ExitCode == 0 ? mergeBase.Stdout.Trim() : "";
        }
        Directory.CreateDirectory(Path.Combine(registration, NoHooksFolder));
        return new Workspace(repoPath, worktreePath, branch, registration, gitFileContent, baseCommit);
    }

    public async Task<bool> MatchesBaseAsync(Workspace workspace, GitHubRepository repository, CancellationToken ct)
    {
        using var guard = await LockRepoAsync(workspace.RepoPath, ct);
        Verify(workspace, ct);
        var origin = await git.RunCheckedAsync(null, ["-C", workspace.RepoPath], ["remote", "get-url", "--all", "origin"], ct);
        if (GitHubRepository.FromOrigin(origin.TrimEnd('\r', '\n')) != repository) return false;
        var head = await RunInWorktreeAsync(workspace, ["rev-parse", "--verify", "HEAD"], ct);
        return head.TrimEnd('\r', '\n') == workspace.BaseCommit;
    }

    public async Task<bool> IncludesMergeAsync(Workspace workspace, string revision, CancellationToken ct)
    {
        if (revision.Length != 40 || !revision.All(char.IsAsciiHexDigit) ||
            workspace.BaseCommit.Length != 40 || !workspace.BaseCommit.All(char.IsAsciiHexDigit)) return false;
        using var guard = await LockRepoAsync(workspace.RepoPath, ct);
        var result = await git.RunAsync(null, [.. WorktreeOptions(workspace), "--no-replace-objects", "--no-lazy-fetch"],
            ["merge-base", "--is-ancestor", revision, workspace.BaseCommit], ct,
            new Dictionary<string, string> { ["GIT_GRAFT_FILE"] = Path.Combine(workspace.GitDir, NoHooksFolder, "no-grafts") });
        return result.ExitCode == 0;
    }

    public async Task<bool> CommitExistsAsync(string repoPath, string commit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commit) || commit.StartsWith('-')) return false;
        repoPath = Path.GetFullPath(repoPath);
        using var _ = await LockRepoAsync(repoPath, ct);
        var (repoGitDir, _) = await ProbeRepositoryAsync(repoPath, ct);
        var result = await git.RunAsync(null, RepoOptions(repoPath, repoGitDir),
            ["rev-parse", "--verify", "--quiet", "--end-of-options", commit + "^{commit}"], ct);
        return result.ExitCode == 0;
    }

    public async Task ValidateCandidateAsync(Workspace workspace, string commit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(commit) || commit.StartsWith('-'))
            throw new WorkspaceException("candidate unavailable: invalid commit.");
        using (await LockRepoAsync(workspace.RepoPath, ct))
        {
            Verify(workspace, ct);
            var (_, commonDir) = await ProbeRepositoryAsync(workspace.RepoPath, ct);
            var registrations = Path.Combine(commonDir, "worktrees");
            if (!Directory.Exists(registrations)) throw new WorkspaceException("candidate unavailable: registration missing.");
            var matches = Directory.EnumerateDirectories(registrations)
                .Where(path => SameDirectory(path, workspace.GitDir)).ToArray();
            if (matches.Length != 1) throw new WorkspaceException("candidate unavailable: registration missing or ambiguous.");
            var registration = matches[0];
            try
            {
                var registeredFile = Path.GetFullPath(File.ReadAllText(Path.Combine(registration, "gitdir")).Trim(), registration);
                var pointer = File.ReadAllText(GitFilePath(workspace.Path)).Trim();
                var linkedCommon = Path.GetFullPath(File.ReadAllText(Path.Combine(registration, "commondir")).Trim(), registration);
                if (!SameDirectory(linkedCommon, commonDir))
                    throw new WorkspaceException("candidate unavailable: repository common directory changed.");
                if (!pointer.StartsWith("gitdir:", StringComparison.Ordinal) ||
                    !string.Equals(Path.GetFileName(registeredFile), ".git", StringComparison.Ordinal) ||
                    !SameDirectory(Path.GetDirectoryName(registeredFile)!, workspace.Path) ||
                    !SameDirectory(Path.GetFullPath(pointer[7..].Trim(), workspace.Path), registration))
                    throw new WorkspaceException("candidate unavailable: registration identity changed.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new WorkspaceException("candidate unavailable: cannot read registration: " + ex.Message);
            }
            string[] candidateOptions = [.. WorktreeOptions(workspace), "--no-replace-objects"];
            // One process for both: the peeled HEAD commit, then HEAD's full symbolic name ("HEAD" when detached).
            var heads = await git.RunAsync(workspace.Path, candidateOptions, ["rev-parse", "HEAD^{commit}", "--symbolic-full-name", "HEAD"], ct);
            var headLines = heads.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (heads.ExitCode != 0 || headLines.Length != 2 || headLines[1] != "refs/heads/" + workspace.Branch || headLines[0] != commit)
                throw new WorkspaceException("candidate unavailable: branch or commit changed.");

            var dirty = new WorkspaceException("candidate unavailable: worktree is dirty or cannot be inspected.");
            var simple = await InspectSimpleCandidateAsync(workspace, candidateOptions, ct);
            if (simple is { HasUntracked: true }) throw dirty;
            if (simple is not null && validatedCandidates.TryGetValue(workspace.GitDir, out var previous)
                && previous == new ValidatedCandidate(commit, simple.Fingerprint))
                return; // Same commit, index bytes, entries and file bytes as a snapshot already proved clean.

            var staged = await git.RunAsync(workspace.Path, candidateOptions,
                ["diff", "--cached", "--quiet", "--no-ext-diff", "--ignore-submodules=none", commit, "--"], ct);
            if (staged.ExitCode != 0) throw new WorkspaceException("candidate unavailable: index differs from commit.");

            if (simple is not null)
            {
                var clean = await MatchesIndexAsync(workspace, candidateOptions, simple, ct);
                if (clean == false) throw dirty;
                // Record the snapshot only if no file changed while git read it.
                if (clean == true && await FingerprintAsync(workspace, simple.Index, simple.Listing, ct) == simple.Fingerprint)
                {
                    validatedCandidates[workspace.GitDir] = new ValidatedCandidate(commit, simple.Fingerprint);
                    return;
                }
            }

            var changes = await ChangedFilesFromBaseLockedAsync(workspace with { BaseCommit = commit }, ct, noReplaceObjects: true);
            if (changes is null || changes.Count != 0) throw dirty;
        }
    }

    private sealed record ValidatedCandidate(string Commit, string Fingerprint);

    private sealed record RepositorySettings(bool SparseCheckout, bool IgnoreCase, bool FileMode);

    /// <summary>The tracked entries of a worktree that needs no special handling, and a fingerprint of it.</summary>
    private sealed record SimpleCandidate(bool HasUntracked, IReadOnlyList<IndexEntry> Index, string Listing, string Fingerprint);

    private sealed record IndexEntry(string Mode, string Blob, string Path);

    /// <summary>
    /// Lists the worktree in one git process and decides whether the fast exact check applies: no sparse checkout, no
    /// assume-unchanged or skip-worktree flags, no conflicts, gitlinks or symbolic links, and every tracked path a regular
    /// file. Returns null when the full temporary-index check must decide instead.
    /// </summary>
    private async Task<SimpleCandidate?> InspectSimpleCandidateAsync(Workspace workspace, string[] options, CancellationToken ct)
    {
        var settings = await SettingsAsync(workspace, options, ct);
        if (settings is null || settings.SparseCheckout) return null;
        var listing = await git.RunAsync(workspace.Path, [.. options, "-c", "core.untrackedCache=false"],
            ["ls-files", "-z", "-v", "--stage", "--others", "--exclude-standard"], ct, strictUtf8Stdout: true);
        if (listing.ExitCode != 0) return null;
        var index = new List<IndexEntry>();
        foreach (var line in listing.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // Untracked: "? <path>". Tracked: "<tag> <mode> <blob> <stage>\t<path>", tag H for an ordinary entry.
            if (line.StartsWith("? ", StringComparison.Ordinal)) return new SimpleCandidate(true, [], listing.Stdout, "");
            var tab = line.IndexOf('\t');
            var fields = tab < 0 ? [] : line[..tab].Split(' ');
            if (fields.Length != 4 || fields[0] != "H" || fields[3] != "0" || fields[1] is not ("100644" or "100755")) return null;
            var path = line[(tab + 1)..];
            // hash-object --stdin-paths reads one path per line and unquotes C-style quoted lines.
            if (path.Contains('\n') || path.StartsWith('"')) return null;
            index.Add(new IndexEntry(fields[1], fields[2], path));
        }
        foreach (var entry in index)
        {
            var info = new FileInfo(Path.Combine(workspace.Path, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            // Where git tracks the executable bit, a changed bit is a change add -A would stage: let the full check decide.
            // Windows has no executable bit to compare, so there any executable entry goes to the full check.
            if (settings.FileMode && (OperatingSystem.IsWindows() ? entry.Mode == "100755"
                    : ((info.UnixFileMode & UnixFileMode.UserExecute) != 0) != (entry.Mode == "100755"))) return null;
        }
        var fingerprint = await FingerprintAsync(workspace, index, listing.Stdout, ct);
        return fingerprint is null ? null : new SimpleCandidate(false, index, listing.Stdout, fingerprint);
    }

    /// <summary>
    /// True when git's own hash of every tracked file, with the same attributes and clean filters as <c>add -A</c>, equals
    /// its index blob; the index already equals the commit. False when a file differs. Null when git could not tell.
    /// Content is always read in full, so an edit that keeps size and timestamp is found.
    /// </summary>
    private async Task<bool?> MatchesIndexAsync(Workspace workspace, string[] options, SimpleCandidate candidate, CancellationToken ct)
    {
        if (candidate.Index.Count == 0) return true;
        var hashes = await git.RunAsync(workspace.Path, options, ["hash-object", "--stdin-paths"], ct,
            input: string.Concat(candidate.Index.Select(e => e.Path + "\n")));
        if (hashes.ExitCode != 0) return null;
        var actual = hashes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (actual.Length != candidate.Index.Count) return null;
        return candidate.Index.Select(e => e.Blob).SequenceEqual(actual, StringComparer.Ordinal);
    }

    /// <summary>
    /// SHA-256 over the real index bytes, the listing and the raw bytes of every tracked file, or null when a file cannot
    /// be read. Equal fingerprints for the same commit mean git would reach the same answer.
    /// </summary>
    private static async Task<string?> FingerprintAsync(Workspace workspace, IReadOnlyList<IndexEntry> index, string listing, CancellationToken ct)
    {
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var stream = File.OpenRead(Path.Combine(workspace.GitDir, "index")))
                hash.AppendData(await SHA256.HashDataAsync(stream, ct));
            hash.AppendData(Encoding.UTF8.GetBytes(listing));
            foreach (var entry in index)
            {
                ct.ThrowIfCancellationRequested();
                await using var stream = OpenCheckpointFile(Path.Combine(workspace.Path, entry.Path.Replace('/', Path.DirectorySeparatorChar)));
                hash.AppendData(await SHA256.HashDataAsync(stream, ct));
            }
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or WorkspaceException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>core.sparseCheckout</c>, <c>core.ignoreCase</c> and <c>core.fileMode</c>, read in one git process the first time
    /// a workspace needs them and kept for that workspace. Null when git could not read them.
    /// </summary>
    private async Task<RepositorySettings?> SettingsAsync(Workspace workspace, string[] options, CancellationToken ct)
    {
        if (repositorySettings.TryGetValue(workspace.GitDir, out var cached)) return cached;
        var result = await git.RunAsync(workspace.Path, options,
            ["config", "--type=bool", "--get-regexp", @"^core\.(sparsecheckout|ignorecase|filemode)$"], ct);
        // Exit 1: none of the keys is set, so every default applies.
        if (result.ExitCode is not (0 or 1)) return null;
        var values = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => line.Split(' ', 2)).Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last()[1] == "true", StringComparer.OrdinalIgnoreCase);
        var settings = new RepositorySettings(
            values.GetValueOrDefault("core.sparsecheckout"), values.GetValueOrDefault("core.ignorecase"),
            values.TryGetValue("core.filemode", out var fileMode) ? fileMode : true);
        return repositorySettings.GetOrAdd(workspace.GitDir, settings);
    }

    private static bool SameDirectory(string left, string right)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                using var a = new SafeFileHandle((IntPtr)OpenUnix(left, 0x10000 | 0x80000), true);
                using var b = new SafeFileHandle((IntPtr)OpenUnix(right, 0x10000 | 0x80000), true);
                if (a.IsInvalid || b.IsInvalid) return false;
                var x = new byte[256]; var y = new byte[256];
                if (Statx((int)a.DangerousGetHandle(), "", 0x1000, 0x100, x) != 0 ||
                    Statx((int)b.DangerousGetHandle(), "", 0x1000, 0x100, y) != 0) return false;
                return (BitConverter.ToUInt32(x, 0) & 0x100) != 0 && (BitConverter.ToUInt32(y, 0) & 0x100) != 0 &&
                    BitConverter.ToUInt64(x, 32) == BitConverter.ToUInt64(y, 32) &&
                    BitConverter.ToUInt32(x, 136) == BitConverter.ToUInt32(y, 136) &&
                    BitConverter.ToUInt32(x, 140) == BitConverter.ToUInt32(y, 140);
            }
            if (OperatingSystem.IsWindows())
            {
                using var a = OpenDirectory(left, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                using var b = OpenDirectory(right, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                return !a.IsInvalid && !b.IsInvalid && GetFileInformationByHandle(a, out var x) &&
                    GetFileInformationByHandle(b, out var y) && x.Volume == y.Volume && x.IndexHigh == y.IndexHigh && x.IndexLow == y.IndexLow;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or DllNotFoundException or EntryPointNotFoundException) { }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DirectoryInformation
    {
        public uint Attributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle OpenDirectory(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out DirectoryInformation info);

    public async Task VerifyAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        Verify(workspace, ct);
    }

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        Verify(workspace, ct);
        return await StatusAsync(workspace, ct);
    }

    /// <summary>
    /// <see cref="ChangedFilesAsync"/> without the tamper checks, so tests can show the git command's options protect
    /// on their own. Never used by the factory.
    /// </summary>
    internal async Task<IReadOnlyList<string>> ListChangesUncheckedAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        return await StatusAsync(workspace, ct);
    }

    public async Task<IReadOnlyList<string>> TestImpactChangesAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        Verify(workspace, ct);
        return ParseStatus(await RunInWorktreeAsync(workspace,
            ["status", "--porcelain=v1", "-z", "--no-renames", "--untracked-files=all", "--ignore-submodules=all"], ct));
    }

    private async Task<IReadOnlyList<string>> StatusAsync(Workspace workspace, CancellationToken ct)
    {
        var output = await RunInWorktreeAsync(workspace,
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=all"], ct);
        return ParseStatus(output);
    }

    public async Task VerifyRepairHeadAsync(Workspace workspace, string parent, CancellationToken ct)
    {
        using var locked = await LockRepoAsync(workspace.RepoPath, ct);
        await VerifyRepairHeadLockedAsync(workspace, parent, ct);
    }

    private async Task VerifyRepairHeadLockedAsync(Workspace ws, string parent, CancellationToken ct)
    {
        Verify(ws, ct);
        var heads = (await git.RunCheckedAsync(ws.Path, [.. WorktreeOptions(ws), "--no-replace-objects"],
            ["rev-parse", "HEAD^{commit}", "--symbolic-full-name", "HEAD"], ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (heads.Length != 2 || heads[0] != parent || heads[1] != "refs/heads/" + ws.Branch)
            throw new WorkspaceException("Final-suite repair branch or parent changed.");
    }

    public Task<string> CommitRepairAsync(Workspace workspace, string parent, string message, CancellationToken ct) =>
        CommitGuardedAsync(workspace, parent, message, null, ct);

    public Task<string> CommitCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, string message, CancellationToken ct) =>
        CommitGuardedAsync(workspace, checkpoint.Head, message, checkpoint, ct);

    private async Task<string> CommitGuardedAsync(Workspace workspace, string parent, string message,
        WorkspaceCheckpoint? checkpoint, CancellationToken ct)
    {
        using var locked = await LockRepoAsync(workspace.RepoPath, ct);
        if (checkpoint is not null && await ProbeCheckpointLockedAsync(workspace, ct) != checkpoint)
            throw new WorkspaceException("The retained handoff candidate changed before commit.");
        await VerifyRepairHeadLockedAsync(workspace, parent, ct);
        var options = new List<string>(WorktreeOptions(workspace)) { "--no-replace-objects" };
        await git.RunCheckedAsync(workspace.Path, options, ["add", "-A"], ct);
        if (await FindNewGitlinkAsync(workspace, ct) is { } gitlink)
        {
            await RunInWorktreeAsync(workspace, ["reset", "--quiet"], ct);
            throw NestedRepository(gitlink);
        }
        var tree = (await git.RunCheckedAsync(workspace.Path, options, ["write-tree"], ct)).Trim();
        if (checkpoint is not null && tree != checkpoint.Tree)
            throw new WorkspaceException("The staged tree differs from the reviewed handoff candidate.");
        if (tree == (await git.RunCheckedAsync(workspace.Path, options, ["rev-parse", parent + "^{tree}"], ct)).Trim())
            throw new WorkspaceException("nothing to commit.");
        // Do not let git commit re-read HEAD to choose a parent. Publish the exact child only if
        // the named run branch still has its expected value, even if an external writer ignored our lock.
        var child = (await git.RunCheckedAsync(workspace.Path, options, ["commit-tree", tree, "-p", parent, "-m", message], ct)).Trim();
        await VerifyRepairHeadLockedAsync(workspace, parent, ct);
        await git.RunCheckedAsync(workspace.Path, options, ["update-ref", "--no-deref", "refs/heads/" + workspace.Branch, child, parent], ct);
        await VerifyRepairHeadLockedAsync(workspace, child, CancellationToken.None);
        return child;
    }

    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        Verify(workspace, ct);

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

    public async Task<(int Added, int Removed)?> CountLinesAsync(Workspace workspace, string commitSha, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        Verify(workspace, ct);
        var output = await RunInWorktreeAsync(workspace,
            ["show", "--numstat", "--format=", "--no-renames", "--no-ext-diff", "--no-textconv", commitSha, "--"], ct);
        int added = 0, removed = 0;
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('\t');
            if (parts.Length < 3) continue;
            // Binary files show "-" and count 0.
            if (int.TryParse(parts[0], out var a)) added += a;
            if (int.TryParse(parts[1], out var d)) removed += d;
        }
        return (added, removed);
    }

    public async Task<string> DiffAsync(Workspace workspace, CancellationToken ct) =>
        (await DiffAgainstAsync(workspace, "HEAD", false, null, ct)).Full;

    public Task<ReviewDiff> ReviewDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        DiffAgainstAsync(workspace, "HEAD", true, previousTree, ct);

    public Task<ReviewDiff> BlockedCandidateDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        DiffAgainstAsync(workspace, "HEAD", true, previousTree, ct, blockedCandidate: true);

    public async Task<string?> SnapshotAsync(Workspace workspace, CancellationToken ct) =>
        (await DiffAgainstAsync(workspace, "HEAD", true, null, ct)).Tree;

    public async Task<string?> VerificationCandidateAsync(Workspace workspace, CancellationToken ct)
    {
        var checkpoint = await ProbeCheckpointAsync(workspace, ct);
        return System.Text.Json.JsonSerializer.Serialize(checkpoint);
    }

    public async Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct)
    {
        if (workspace.BaseCommit.Length == 0)
            throw new WorkspaceException("the workspace has no base commit.");
        return (await DiffAgainstAsync(workspace, workspace.BaseCommit, false, null, ct)).Full;
    }

    public async Task<string> DiffAtCommitAsync(Workspace workspace, string commit, CancellationToken ct)
    {
        using var guard = await LockRepoAsync(workspace.RepoPath, ct);
        Verify(workspace, ct);
        if (workspace.BaseCommit.Length == 0 || commit.Length == 0 || commit.StartsWith('-'))
            throw new WorkspaceException("Committed review endpoints are unavailable.");
        return await git.RunCheckedAsync(workspace.Path, [.. WorktreeOptions(workspace), "--no-replace-objects", "--attr-source=" + commit],
            ["diff", "--no-ext-diff", "--no-textconv", "--ignore-submodules=none", "--submodule=short", "--no-color", workspace.BaseCommit, commit, "--"],
            ct, strictUtf8Stdout: true);
    }

    public async Task<IReadOnlyList<string>> ChangedFilesAtCommitAsync(Workspace workspace, string commit, CancellationToken ct)
    {
        using var guard = await LockRepoAsync(workspace.RepoPath, ct);
        Verify(workspace, ct);
        if (workspace.BaseCommit.Length == 0 || commit.Length == 0 || commit.StartsWith('-'))
            throw new WorkspaceException("Committed review endpoints are unavailable.");
        var names = await git.RunCheckedAsync(workspace.Path, [.. WorktreeOptions(workspace), "--no-replace-objects"],
            ["diff", "--name-only", "-z", "--no-ext-diff", "--no-textconv", "--ignore-submodules=none", workspace.BaseCommit, commit, "--"], ct,
            strictUtf8Stdout: true);
        return names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Net changed paths from <see cref="Workspace.BaseCommit"/> to the current worktree, including nonignored untracked
    /// files; null when unavailable. The full temporary-index check that candidate validation falls back to.
    /// </summary>
    internal async Task<IReadOnlyList<string>?> ChangedFilesFromBaseAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        return await ChangedFilesFromBaseLockedAsync(workspace, ct);
    }

    private async Task<IReadOnlyList<string>?> ChangedFilesFromBaseLockedAsync(Workspace workspace, CancellationToken ct, bool noReplaceObjects = false)
    {
        Verify(workspace, ct); // Unsafe worktrees are not ordinary uncertainty.
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(workspace.BaseCommit) || workspace.BaseCommit.StartsWith('-')) return null;

        var indexFile = Path.Combine(workspace.GitDir, "cfactory-routing-index-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = indexFile };
        string[] options = [.. WorktreeOptions(workspace), .. (noReplaceObjects ? new[] { "--no-replace-objects" } : Array.Empty<string>()), "-c", "core.splitIndex=false", "-c", "core.ignoreStat=false",
            "-c", "core.untrackedCache=false"];
        string? newGitlink = null;
        var ownsIndex = false;
        try
        {
            // An absent path in a sparse checkout need not be a deletion; don't route from that partial worktree.
            var settings = await SettingsAsync(workspace, options, ct) ?? throw new WorkspaceException("git config could not be read.");
            if (settings.SparseCheckout)
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }

            // Use the real index's tracking information: read-tree HEAD alone would lose staged, force-added files.
            // Nothing stages into the real index. add -A below supplies the current contents, not the staged versions.
            await using (var source = new FileStream(Path.Combine(workspace.GitDir, "index"), FileMode.Open,
                FileAccess.Read, FileShare.Read | FileShare.Delete, 81920, useAsync: true))
            await using (var destination = new FileStream(indexFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                ownsIndex = true;
                await source.CopyToAsync(destination, ct);
            }

            var tracked = (await Read(["ls-files", "--stage", "-v", "-z"])).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            var trackedGitlinks = tracked.Where(IsTrackedGitlink).ToArray();
            // A conflicted gitlink does not have a single recorded pointer to preserve.
            if (trackedGitlinks.Any(entry => !entry.AsSpan(0, entry.IndexOf('\t')).EndsWith(" 0", StringComparison.Ordinal)))
            {
                ct.ThrowIfCancellationRequested();
                return null;
            }

            // -v marks assume-unchanged with lowercase tags, and skip-worktree with S (or s if both are set).
            // These are separate update-index modes, not flags that can be cleared in a single invocation.
            await ClearFlag("--no-assume-unchanged", entry => char.IsAsciiLetterLower(entry[0]));
            await ClearFlag("--no-skip-worktree", entry => entry[0] is 'S' or 's');

            // Clearing flags alone leaves cached stat data. Reinsert the tracked entries (including force-added
            // paths) without stat data so even an edit preserving size and mtime is read by add -A.
            await Read(["read-tree", "--empty"]);
            if (tracked.Length != 0)
            {
                // Seed gitlink paths as ordinary tracked files just for staging. Git then sees file or directory
                // replacements (even an ignored file at the tracked path) without inspecting a submodule's state.
                var placeholder = trackedGitlinks.Length == 0 ? null
                    : (await Read(["hash-object", "-w", "--stdin"], "")).Trim();
                // Strip the two-character ls-files -v prefix from ordinary entries for --index-info.
                var entries = string.Concat(tracked.Select(entry => IsTrackedGitlink(entry)
                    ? $"100644 {placeholder} 0\t{IndexEntryPath(entry)}\0" : entry[2..] + "\0"));
                await Read(["update-index", "-z", "--index-info"], entries);
            }
            await Read(["add", "-A"]);

            var staged = await Read(["ls-files", "--stage", "-z"]);
            // No gitlinks were seeded as such. Any found now may be a nested repository that appeared after Verify.
            newGitlink = Gitlinks(staged).FirstOrDefault();
            if (newGitlink is null)
            {
                if (trackedGitlinks.Length != 0)
                {
                    var pathComparer = settings.IgnoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                    var stagedPaths = staged.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                        .Select(IndexEntryPath).ToHashSet(pathComparer);
                    var stagedDirectories = stagedPaths.SelectMany(GitParentPaths).ToHashSet(pathComparer);
                    var uninitialized = trackedGitlinks.Where(entry =>
                    {
                        var path = IndexEntryPath(entry);
                        return !stagedPaths.Contains(path) && !stagedDirectories.Contains(path)
                            && !GitParentPaths(path).Any(stagedPaths.Contains)
                            && !HasBlockingWorktreeAncestor(workspace.Path, path, ct);
                    }).ToArray();
                    if (uninitialized.Length != 0)
                    {
                        // Only restore recorded index entries, never deletions from the index. A link newly staged
                        // at a path not in HEAD without a checkout is ambiguous, so don't return partial names.
                        var committed = Gitlinks(await Read(["ls-tree", "-r", "-z", "HEAD"]));
                        if (uninitialized.Any(entry => !committed.Contains(IndexEntryPath(entry))))
                        {
                            ct.ThrowIfCancellationRequested();
                            return null;
                        }
                        await Read(["update-index", "-z", "--index-info"],
                            string.Concat(uninitialized.Select(entry => entry[2..] + "\0")));
                    }
                }

                // Cached name-only diff compares tree/index entries, not submodule worktrees. Override the usual
                // ignore setting here so pointer updates, additions, deletions and type changes are all visible.
                var names = await Read(["diff", "--cached", "--name-only", "-z", "--no-renames", "--no-ext-diff",
                    "--no-textconv", "--ignore-submodules=none", workspace.BaseCommit, "--"]);
                ct.ThrowIfCancellationRequested();
                return names.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            }

            async Task ClearFlag(string flag, Func<string, bool> matches)
            {
                var paths = string.Concat(tracked.Where(matches).Select(entry => IndexEntryPath(entry) + "\0"));
                if (paths.Length == 0) return;
                await Read(["update-index", flag, "-z", "--stdin"], paths);
            }
        }
        catch (Exception ex) when (ex is WorkspaceException or IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            if (ownsIndex)
            {
                try { await DeleteTemporaryIndexFileAsync(indexFile + ".lock"); }
                finally { await DeleteTemporaryIndexFileAsync(indexFile); }
            }
        }

        ct.ThrowIfCancellationRequested();
        throw NestedRepository(newGitlink!);

        Task<string> Read(string[] command, string? input = null) =>
            git.RunCheckedAsync(workspace.Path, options, command, ct, env, input, strictUtf8Stdout: true);
    }

    internal static async Task DeleteTemporaryIndexFileAsync(string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return; // The index is already gone with its directory.
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && attempt < 10 && (ex is IOException or UnauthorizedAccessException))
            {
                // A killed Git for Windows child may still be releasing an index handle after its launcher exits.
                await Task.Delay(TimeSpan.FromMilliseconds(50));
            }
        }
    }

    private async Task<ReviewDiff> DiffAgainstAsync(Workspace workspace, string against, bool snapshot, string? previousTree, CancellationToken ct, bool blockedCandidate = false)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        Verify(workspace, ct);

        // A temporary index: staging the untracked files for the diff must not touch the worktree's real index.
        var indexFile = Path.Combine(workspace.GitDir, "cfactory-diff-index-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = indexFile };
        try
        {
            var realIndex = Path.Combine(workspace.GitDir, "index");
            if (blockedCandidate && File.Exists(realIndex))
            {
                File.Copy(realIndex, indexFile);
                File.SetAttributes(indexFile, File.GetAttributes(indexFile) & ~FileAttributes.ReadOnly);
            }
            else
                await RunInWorktreeAsync(workspace, ["read-tree", "HEAD"], ct, env);
            await RunInWorktreeAsync(workspace, ["add", "-A"], ct, env);

            if (await FindNewGitlinkAsync(workspace, ct, env) is { } gitlink)
                throw NestedRepository(gitlink);

            // core.quotepath is a git option, not part of the command: a failure then reads "git diff failed: ...".
            Task<string> Diff(string tree, bool forRepair = false) => git.RunCheckedAsync(workspace.Path,
                [.. WorktreeOptions(workspace), "-c", "core.quotepath=false",
                 .. (forRepair ? new[] { "-c", "diff.suppressBlankEmpty=false" } : Array.Empty<string>())],
                ["diff", "--cached", "--no-ext-diff", "--no-textconv", "--no-color", "-M",
                 .. (forRepair ? new[] { "--src-prefix=a/", "--dst-prefix=b/" } : Array.Empty<string>()),
                 .. (blockedCandidate && forRepair ? new[] { "--ignore-submodules=none", "--submodule=short" } : Array.Empty<string>()), tree, "--"], ct, env);
            var full = await Diff(against);
            if (!snapshot) return new(full);
            var current = (await RunInWorktreeAsync(workspace, ["write-tree"], ct, env)).Trim();
            // The repair line map needs standard paths and a context prefix even on empty lines.
            if (blockedCandidate && previousTree is not null)
            {
                // A captured tree is not a ref and may have been pruned. Do not mask other git failures.
                var exists = await git.RunAsync(workspace.Path, WorktreeOptions(workspace), ["cat-file", "-e", previousTree], ct);
                if (exists.ExitCode == 1 && (string.IsNullOrWhiteSpace(exists.Stderr) || exists.Stderr.Contains("not a valid object", StringComparison.OrdinalIgnoreCase)))
                    previousTree = null;
                else if (exists.ExitCode != 0)
                    throw GitProcess.Failure(["cat-file", "-e", previousTree], exists);
            }
            var repair = previousTree is null ? null : previousTree == current ? "" : await Diff(previousTree, forRepair: true);
            return new(full, current, repair)
            {
                CountPostImageLinesAsync = repair is null ? null : (path, token) => CountTextLinesAsync(workspace, current, path, token),
            };
        }
        finally
        {
            File.Delete(indexFile);
        }
    }

    private async Task<int?> CountTextLinesAsync(Workspace workspace, string tree, string path, CancellationToken ct)
    {
        // Read only from the captured tree, not the live filesystem or its links. A literal pathspec
        // cannot supply options or patterns. A directory can match descendants, so require the exact result.
        GitResult result;
        try
        {
            result = await git.RunAsync(workspace.Path, [.. WorktreeOptions(workspace), "-c", "core.quotepath=false"],
                ["grep", "--count", "-I", "--basic-regexp", "--no-color", "--no-textconv", "--no-recurse-submodules", "--full-name",
                 "--max-depth=0", "-e", "^", tree, "--", ":(top,literal)" + path], ct);
        }
        catch (WorkspaceException)
        {
            return null; // Optional location evidence; independent grounds remain valid.
        }
        var prefix = $"{tree}:{path}:";
        return result.ExitCode == 0 && result.Stdout.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(result.Stdout.AsSpan(prefix.Length).TrimEnd(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var count) ? count : null;
    }

    public async Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        return await ProbeCheckpointLockedAsync(workspace, ct);
    }

    public async Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);
        var actual = await ProbeCheckpointLockedAsync(workspace, ct);
        if (actual != checkpoint)
            throw new WorkspaceException("checkpoint is stale: workspace identity or contents changed.");
    }

    private async Task<WorkspaceCheckpoint> ProbeCheckpointLockedAsync(Workspace workspace, CancellationToken ct)
    {
        Verify(workspace, ct);
        var (_, commonDir) = await ProbeRepositoryAsync(workspace.RepoPath, ct);
        var registration = FindRegistration(commonDir, Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace.Path)));
        if (registration is null || !string.Equals(Path.GetFullPath(registration), Path.GetFullPath(workspace.GitDir), StringComparison.OrdinalIgnoreCase)
            || !GitFilePointsAt(workspace.Path, registration))
            throw new WorkspaceException("checkpoint unavailable: worktree registration is missing or changed.");

        var branchResult = await git.RunAsync(workspace.Path, WorktreeOptions(workspace), ["symbolic-ref", "--quiet", "HEAD"], ct);
        if (branchResult.ExitCode != 0 || branchResult.Stdout.Trim() != "refs/heads/" + workspace.Branch)
            throw new WorkspaceException("checkpoint unavailable: worktree branch changed or HEAD is detached.");
        var branch = branchResult.Stdout.Trim();
        var head = (await RunInWorktreeAsync(workspace, ["rev-parse", "--verify", "HEAD^{commit}"], ct)).Trim();
        var indexFile = Path.Combine(workspace.GitDir, "cfactory-checkpoint-index-" + Guid.NewGuid().ToString("N"));
        var env = new Dictionary<string, string> { ["GIT_INDEX_FILE"] = indexFile };
        try
        {
            var realIndex = Path.Combine(workspace.GitDir, "index");
            if (File.Exists(realIndex))
            {
                File.Copy(realIndex, indexFile);
                File.SetAttributes(indexFile, File.GetAttributes(indexFile) & ~FileAttributes.ReadOnly);
            }
            else
                await RunInWorktreeAsync(workspace, ["read-tree", head], ct, env);
            // Include even ignored paths tracked only by the real index in the byte identity.
            string[] listCommand = ["ls-files", "-z", "--cached", "--others", "--exclude-standard"];
            var list = await git.RunAsync(workspace.Path, WorktreeOptions(workspace), listCommand, ct, env, strictUtf8Stdout: true);
            if (list.ExitCode != 0) throw GitProcess.Failure(listCommand, list);
            var content = await HashWorktreeAsync(workspace.Path, list.Stdout, ct);
            await RunInWorktreeAsync(workspace, ["add", "-A"], ct, env);
            if (await FindNewGitlinkAsync(workspace, ct, env) is { } gitlink)
                throw NestedRepository(gitlink);
            var tree = (await RunInWorktreeAsync(workspace, ["write-tree"], ct, env)).Trim();
            return new WorkspaceCheckpoint(Path.GetFullPath(workspace.RepoPath), Path.GetFullPath(workspace.Path),
                Path.GetFullPath(registration), branch, head, tree, content);
        }
        finally
        {
            // Git for Windows descendants can retain inherited handles briefly after the launcher exits.
            // Cleanup must finish even when the probe's cancellation token has already been cancelled.
            try { await DeleteTemporaryIndexFileAsync(indexFile + ".lock"); }
            finally { await DeleteTemporaryIndexFileAsync(indexFile); }
        }
    }

    private static async Task<string> HashWorktreeAsync(string root, string paths, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            var bytes = Encoding.UTF8.GetBytes(value);
            hash.AppendData(BitConverter.GetBytes(bytes.Length));
            hash.AppendData(bytes);
        }
        foreach (var path in paths.Split('\0', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            Add(path);
            var full = Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar));
            var info = new FileInfo(full);
            if (info.LinkTarget is { } target) { Add("link"); Add(target); }
            else if (!info.Exists) Add("missing");
            else
            {
                Add("file");
                await using var stream = OpenCheckpointFile(full);
                var digest = await SHA256.HashDataAsync(stream, ct);
                hash.AppendData(digest);
            }
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    // Opening nonblocking before inspecting the descriptor prevents a FIFO replacement from hanging the repo lock.
    // statx operates on the opened descriptor, not a path that could have changed since inspection.
    [DllImport("libc", SetLastError = true, EntryPoint = "open")]
    private static extern int OpenUnix(string path, int flags);
    [DllImport("libc", SetLastError = true, EntryPoint = "statx")]
    private static extern int Statx(int fd, string path, int flags, uint mask, byte[] result);

    private static FileStream OpenCheckpointFile(string path)
    {
        if (OperatingSystem.IsWindows()) return File.OpenRead(path);
        if (!OperatingSystem.IsLinux())
            throw new WorkspaceException("checkpoint unavailable: safe file inspection is unsupported on this platform.");
        var fd = OpenUnix(path, 0x800 | 0x20000 | 0x80000); // NONBLOCK, NOFOLLOW, CLOEXEC
        if (fd < 0) throw new WorkspaceException("checkpoint unavailable: cannot safely open a worktree file.");
        var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        try
        {
            var stat = new byte[256];
            if (Statx(fd, "", 0x1000, 1, stat) != 0 || (BitConverter.ToUInt16(stat, 28) & 0xF000) != 0x8000)
                throw new WorkspaceException("checkpoint unavailable: unsupported worktree file type.");
            return new FileStream(handle, FileAccess.Read);
        }
        catch { handle.Dispose(); throw; }
    }

    public async Task ResetAsync(Workspace workspace, CancellationToken ct)
    {
        using var _ = await LockRepoAsync(workspace.RepoPath, ct);

        // Verify refuses a nested repository and a directory link, so neither clean nor reset can descend into one.
        Verify(workspace, ct);

        // No -x and no -X: ignored files stay. Hooks are off through WorktreeOptions.
        await RunInWorktreeAsync(workspace, ["reset", "--hard", "--quiet", "--no-recurse-submodules"], ct);
        await RunInWorktreeAsync(workspace, ["clean", "-f", "-d", "--quiet"], ct);
    }

    /// <summary>
    /// Deletes the worktree folder and that worktree's own registration, and nothing else: no <c>worktree prune</c>
    /// (it would drop every registration whose folder or <c>.git</c> file is missing, including other runs'), and no
    /// git command looks inside the folder (its <c>.git</c> file may have been rewritten).
    /// </summary>
    /// <remarks>
    /// The registration is found by its recorded path first. Git records the resolved path (long names, junction
    /// targets), so a <paramref name="worktreePath"/> spelled through a junction, a <c>subst</c> drive or an 8.3 short
    /// name does not match it; then, when <paramref name="branch"/> is given, the single registration whose HEAD is
    /// on that branch is used, but only if <paramref name="worktreePath"/> exists and its own <c>.git</c> file names
    /// that registration. A worktree whose <c>.git</c> file was rewritten or deleted is therefore removed only through
    /// the path match. Either way only <paramref name="worktreePath"/> and that one registration folder are deleted.
    /// </remarks>
    public async Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct)
    {
        repoPath = Path.GetFullPath(repoPath);
        worktreePath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktreePath));

        using var _ = await LockRepoAsync(repoPath, ct);

        var (_, commonDir) = await ProbeRepositoryAsync(repoPath, ct);
        var registration = FindRegistration(commonDir, worktreePath);
        // The branch fallback is used only for the run's own folder: it exists and its .git file names that
        // registration. Otherwise a worktree moved elsewhere keeps its registration, and a foreign folder at the
        // stored path is refused below.
        if (registration is null && branch is not null
            && FindRegistrationOnBranch(commonDir, repoPath, branch) is { } onBranch
            && GitFilePointsAt(worktreePath, onBranch))
            registration = onBranch;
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

    private Task<string> RunInWorktreeAsync(
        Workspace workspace, IReadOnlyList<string> command, CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null) =>
        git.RunCheckedAsync(workspace.Path, WorktreeOptions(workspace), command, ct, environment);

    private static string GitFilePath(string worktreePath) => Path.Combine(worktreePath, ".git");

    /// <summary>
    /// The tamper checks run before git acts on the worktree: the root <c>.git</c> file still has the content git
    /// wrote, and there is no nested <c>.git</c> and no directory link (see <see cref="FindForbiddenEntry"/>).
    /// </summary>
    private static void Verify(Workspace workspace, CancellationToken ct)
    {
        if (!GitFileIsUnchanged(workspace))
            throw new WorkspaceException("workspace tampered: the worktree's .git file was changed.");
        if (FindForbiddenEntry(workspace.Path, ct) is { } forbidden)
            throw forbidden;
    }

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

    private static WorkspaceException DirectoryLink(string relativePath) =>
        new($"workspace tampered: a directory link was found at '{relativePath}'.");

    /// <summary>
    /// Walks the worktree for entries git must never act on, and returns the refusal for the first one found:
    /// <list type="bullet">
    /// <item>a <c>.git</c> file, folder or link below the root, in any letter case and including hidden ones (the
    /// root's own <c>.git</c> file is checked separately);</item>
    /// <item>a directory link (any reparse-point directory, such as a junction). Git for Windows follows junctions
    /// in <c>status</c> and <c>add -A</c>: it would stage files from outside the worktree, and a link back into the
    /// tree makes it recurse until the path length limit.</item>
    /// </list>
    /// Links are never followed by the walk itself, and <paramref name="ct"/> is checked for every folder.
    /// </summary>
    internal static WorkspaceException? FindForbiddenEntry(string root, CancellationToken ct)
    {
        var rootDir = new DirectoryInfo(Path.TrimEndingDirectorySeparator(root));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootDir);
        try
        {
            while (pending.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var directory = pending.Pop();
                var atRoot = directory == rootDir;
                foreach (var entry in directory.EnumerateFileSystemInfos("*", options))
                {
                    var relative = Path.GetRelativePath(rootDir.FullName, entry.FullName).Replace('\\', '/');
                    if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!atRoot) return NestedRepository(relative);
                        continue;
                    }
                    if (entry is not DirectoryInfo subdirectory) continue;
                    if (subdirectory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return DirectoryLink(relative);
                    pending.Push(subdirectory);
                }
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceException($"could not inspect the worktree '{root}': {ex.Message}");
        }
    }

    /// <summary>A gitlink (mode 160000) in the index that HEAD does not have, or null.</summary>
    private async Task<string?> FindNewGitlinkAsync(
        Workspace workspace, CancellationToken ct, IReadOnlyDictionary<string, string>? environment = null)
    {
        // ls-files --stage: "<mode> <object> <stage>\t<path>"; ls-tree -r: "<mode> <type> <object>\t<path>".
        var staged = Gitlinks(await RunInWorktreeAsync(workspace, ["ls-files", "--stage", "-z"], ct, environment));
        if (staged.Count == 0) return null;
        var committed = Gitlinks(await RunInWorktreeAsync(workspace, ["ls-tree", "-r", "-z", "HEAD"], ct));
        return staged.FirstOrDefault(path => !committed.Contains(path));
    }

    private static bool IsTrackedGitlink(string entry) =>
        entry.AsSpan(2).StartsWith(GitlinkMode + " ", StringComparison.Ordinal);

    private static string IndexEntryPath(string entry) => entry[(entry.IndexOf('\t') + 1)..];

    private static IEnumerable<string> GitParentPaths(string path)
    {
        for (var i = path.IndexOf('/'); i >= 0; i = path.IndexOf('/', i + 1))
            yield return path[..i];
    }

    private static bool HasBlockingWorktreeAncestor(string root, string path, CancellationToken ct)
    {
        // An ignored ancestor file won't appear in the staged paths, but still prevents a checkout
        // at this gitlink path. Walk from the root outward so no lookup crosses a link.
        foreach (var parent in GitParentPaths(path))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var attributes = File.GetAttributes(Path.Combine(root, parent));
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false; // An absent ancestor is compatible with an uninitialized gitlink.
            }
        }
        return false;
    }

    private static HashSet<string> Gitlinks(string output) =>
        output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Where(entry => entry.StartsWith(GitlinkMode + " ", StringComparison.Ordinal) && entry.Contains('\t'))
            .Select(entry => entry[(entry.IndexOf('\t') + 1)..])
            .ToHashSet(StringComparer.Ordinal);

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
            string registeredPath;
            try
            {
                var registeredGitFile = File.ReadAllText(gitdirFile).Trim();
                if (registeredGitFile.Length == 0) continue;
                // A relative gitdir (worktree.useRelativePaths) is relative to the admin folder, not to this process.
                registeredPath = Path.TrimEndingDirectorySeparator(
                    Path.GetDirectoryName(Path.GetFullPath(registeredGitFile, adminDir))!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new WorkspaceException($"could not read the worktree registration '{gitdirFile}': {ex.Message}");
            }
            if (string.Equals(registeredPath, worktreePath, StringComparison.OrdinalIgnoreCase)) return adminDir;
        }
        return null;
    }

    /// <summary>
    /// True when <paramref name="worktreePath"/> is a folder whose <c>.git</c> is a file reading
    /// <c>gitdir: &lt;adminDir&gt;</c> (a relative gitdir resolved against the folder; separators and letter case
    /// ignored). Reads files only; nothing is followed.
    /// </summary>
    private static bool GitFilePointsAt(string worktreePath, string adminDir)
    {
        if (!Directory.Exists(worktreePath)) return false;
        var gitFile = GitFilePath(worktreePath);
        if (!File.Exists(gitFile)) return false; // missing, or a folder
        try
        {
            var content = File.ReadAllText(gitFile).Trim();
            const string prefix = "gitdir:";
            if (!content.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var named = Path.TrimEndingDirectorySeparator(Path.GetFullPath(content[prefix.Length..].Trim(), worktreePath));
            return string.Equals(named, Path.TrimEndingDirectorySeparator(Path.GetFullPath(adminDir)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The admin folder of the one registered worktree whose <c>HEAD</c> file is exactly
    /// <c>ref: refs/heads/&lt;branch&gt;</c>, or null when none is; refused when more than one is.
    /// </summary>
    private static string? FindRegistrationOnBranch(string commonDir, string repoPath, string branch)
    {
        var worktrees = Path.Combine(commonDir, "worktrees");
        if (!Directory.Exists(worktrees)) return null;

        var expected = "ref: refs/heads/" + branch;
        var matches = new List<string>();
        foreach (var adminDir in Directory.EnumerateDirectories(worktrees))
        {
            var headFile = Path.Combine(adminDir, "HEAD");
            if (!File.Exists(headFile)) continue;
            string head;
            try
            {
                head = File.ReadAllText(headFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new WorkspaceException($"could not read the worktree registration '{headFile}': {ex.Message}");
            }
            // Git ends the line with a newline; nothing else may differ.
            if (head.EndsWith('\n')) head = head[..^1];
            if (string.Equals(head, expected, StringComparison.Ordinal)) matches.Add(adminDir);
        }

        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new WorkspaceException(
                $"more than one worktree of '{repoPath}' is registered on branch '{branch}'; nothing was removed."),
        };
    }

    /// <summary>
    /// Deletes a folder that may hold read-only files (git makes object files read-only). Directory links, inside
    /// it or the folder itself, are deleted as links and never followed.
    /// </summary>
    private static void DeleteFolder(string path)
    {
        var folder = new DirectoryInfo(path);
        if (!folder.Exists) return;
        try
        {
            DeleteTree(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new WorkspaceException($"could not delete '{path}': {ex.Message}");
        }

        static void DeleteTree(DirectoryInfo directory)
        {
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                directory.Delete(); // a link, the root included: remove the link, never touch its target
                return;
            }
            foreach (var entry in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if (entry is DirectoryInfo subdirectory)
                {
                    DeleteTree(subdirectory);
                    continue;
                }
                if (entry.Attributes.HasFlag(FileAttributes.ReadOnly) && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    entry.Attributes &= ~FileAttributes.ReadOnly;
                entry.Delete();
            }
            if (directory.Attributes.HasFlag(FileAttributes.ReadOnly)) directory.Attributes &= ~FileAttributes.ReadOnly;
            directory.Delete();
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
