using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class GitWorkspaceProviderTests : IDisposable
{
    private const string Branch = "cfactory/run-1";

    private readonly TempRepo repo = new();
    private readonly List<TempRepo> otherRepos = [];
    private readonly GitWorkspaceProvider provider = new();

    public void Dispose()
    {
        foreach (var other in otherRepos) other.Dispose();
        repo.Dispose();
    }

    private TempRepo NewRepo(params string[] files)
    {
        var other = new TempRepo(files);
        otherRepos.Add(other);
        return other;
    }

    private Task<Workspace> CreateRun1Async() =>
        provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-1"), Branch, CancellationToken.None);

    private static async Task<WorkspaceException> ThrowsWorkspaceAsync(Func<Task> action) =>
        await Assert.ThrowsAsync<WorkspaceException>(action);

    [Fact]
    public async Task Create_makes_a_worktree_on_a_new_branch_from_the_base()
    {
        var headBefore = repo.Git("rev-parse", "HEAD");
        var symbolicHeadBefore = repo.Git("symbolic-ref", "HEAD");
        var statusBefore = repo.Git("status", "--porcelain");

        var ws = await CreateRun1Async();

        Assert.Equal(repo.WorktreePath("run-1"), ws.Path);
        Assert.Equal(Branch, ws.Branch);
        Assert.True(Directory.Exists(ws.Path));
        Assert.Equal("a.txt\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
        Assert.Equal(headBefore, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
        Assert.Equal(File.ReadAllText(Path.Combine(ws.Path, ".git")), ws.GitFileContent);
        Assert.True(Directory.Exists(ws.GitDir));

        Assert.Equal(headBefore, repo.Git("rev-parse", "HEAD"));
        Assert.Equal(symbolicHeadBefore, repo.Git("symbolic-ref", "HEAD"));
        Assert.Equal(statusBefore, repo.Git("status", "--porcelain"));
    }

    [Fact]
    public async Task Create_fails_for_a_folder_that_is_not_a_repository()
    {
        var notARepo = Path.Combine(repo.Root, "plain folder");
        Directory.CreateDirectory(notARepo);

        var ex = await ThrowsWorkspaceAsync(() =>
            provider.CreateAsync(notARepo, "main", repo.WorktreePath("run-1"), Branch, CancellationToken.None));

        Assert.Contains("is not a git repository", ex.Message);
    }

    [Fact]
    public async Task Create_fails_for_a_missing_repository_folder()
    {
        var missing = Path.Combine(repo.Root, "missing");

        var ex = await ThrowsWorkspaceAsync(() =>
            provider.CreateAsync(missing, "main", repo.WorktreePath("run-1"), Branch, CancellationToken.None));

        Assert.Contains("is not a git repository", ex.Message);
    }

    [Fact]
    public async Task Create_fails_for_an_unknown_base_branch()
    {
        var ex = await ThrowsWorkspaceAsync(() =>
            provider.CreateAsync(repo.Path, "nope", repo.WorktreePath("run-1"), Branch, CancellationToken.None));

        Assert.Contains("Base branch 'nope' was not found", ex.Message);
        Assert.False(Directory.Exists(repo.WorktreePath("run-1")));
    }

    [Fact]
    public async Task Create_fails_when_the_worktree_folder_exists()
    {
        var folder = repo.WorktreePath("run-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "mine");

        var ex = await ThrowsWorkspaceAsync(CreateRun1Async);

        Assert.Contains("already exists", ex.Message);
        Assert.Equal(["keep.txt"], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "keep.txt")));
        Assert.Equal("", repo.Git("branch", "--list", Branch));
    }

    [Fact]
    public async Task Create_fails_when_the_branch_exists()
    {
        repo.Git("branch", Branch);

        var ex = await ThrowsWorkspaceAsync(CreateRun1Async);

        Assert.Contains($"Branch '{Branch}' already exists", ex.Message);
        Assert.False(Directory.Exists(repo.WorktreePath("run-1")));
    }

    [Fact]
    public async Task Changed_files_is_empty_for_a_fresh_worktree()
    {
        var ws = await CreateRun1Async();

        Assert.Empty(await provider.ChangedFilesAsync(ws, CancellationToken.None));
    }

    [Fact]
    public async Task Changed_files_lists_modified_deleted_and_untracked_files()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        File.Delete(Path.Combine(ws.Path, "b.txt"));
        Directory.CreateDirectory(Path.Combine(ws.Path, "new dir"));
        File.WriteAllText(Path.Combine(ws.Path, "new dir", "ö file.txt"), "new\n");

        var changed = await provider.ChangedFilesAsync(ws, CancellationToken.None);

        Assert.Equal(["a.txt", "b.txt", "new dir/ö file.txt"], changed);
    }

    [Fact]
    public async Task Changed_files_reports_the_new_path_of_a_staged_rename()
    {
        var ws = await CreateRun1Async();
        TempRepo.Run(ws.Path, "mv", "a.txt", "renamed.txt");

        var changed = await provider.ChangedFilesAsync(ws, CancellationToken.None);

        Assert.Equal(["renamed.txt"], changed);
    }

    [Fact]
    public async Task Commit_all_commits_everything_and_returns_the_commit_id()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        File.Delete(Path.Combine(ws.Path, "b.txt"));
        File.WriteAllText(Path.Combine(ws.Path, "c.txt"), "new\n");

        var id = await provider.CommitAllAsync(ws, "Implement the thing\n\nDetails here.", CancellationToken.None);

        Assert.Equal(repo.Git("rev-parse", Branch), id);
        Assert.StartsWith("Implement the thing\n", repo.Git("log", "-1", "--format=%B", Branch) + "\n");
        Assert.Equal($"{TempRepo.UserName} <{TempRepo.UserEmail}>", repo.Git("log", "-1", "--format=%an <%ae>", Branch));
        Assert.Equal("a.txt\nb.txt\nc.txt", repo.Git("diff", "--name-only", "main", Branch));
        Assert.Empty(await provider.ChangedFilesAsync(ws, CancellationToken.None));
    }

    [Fact]
    public async Task Commit_with_nothing_to_commit_fails()
    {
        var ws = await CreateRun1Async();

        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "empty", CancellationToken.None));

        Assert.Equal("nothing to commit.", ex.Message);
        Assert.Equal(repo.Git("rev-parse", "main"), repo.Git("rev-parse", Branch));
    }

    /// <summary>
    /// Commits a <c>.githooks</c> folder whose hooks append their name to a marker file outside every worktree, and
    /// points <c>core.hooksPath</c> at it. Proves that the hooks really run for a plain <c>git commit</c> in this
    /// repository, so their absence later means the provider disabled them.
    /// </summary>
    private string InstallTreeHooks()
    {
        var marker = Path.Combine(repo.Root, "hook-ran.txt");
        var markerForSh = marker.Replace('\\', '/');
        foreach (var hook in new[] { "pre-commit", "commit-msg", "post-commit", "post-checkout" })
            repo.WriteFile(Path.Combine(".githooks", hook), $"#!/bin/sh\necho {hook} >> \"{markerForSh}\"\n");
        repo.Git("add", "-A");
        repo.Git("update-index", "--chmod=+x", ".githooks/pre-commit", ".githooks/commit-msg", ".githooks/post-commit", ".githooks/post-checkout");
        repo.Git("config", "core.hooksPath", ".githooks");
        repo.Git("commit", "--quiet", "-m", "add hooks");

        Assert.True(File.Exists(marker), "the hooks do not run for a plain git commit, so this test would prove nothing");
        var ran = File.ReadAllText(marker);
        Assert.Contains("pre-commit", ran);
        Assert.Contains("post-commit", ran);
        File.Delete(marker);
        return marker;
    }

    [Fact]
    public async Task A_hook_in_the_tree_does_not_run()
    {
        var marker = InstallTreeHooks();

        var ws = await CreateRun1Async();
        Assert.True(File.Exists(Path.Combine(ws.Path, ".githooks", "pre-commit")));
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        await provider.CommitAllAsync(ws, "change", CancellationToken.None);

        Assert.False(File.Exists(marker), "a hook ran: " + (File.Exists(marker) ? File.ReadAllText(marker) : ""));
    }

    [Fact]
    public async Task Hooks_from_the_global_hooks_path_do_not_run_either()
    {
        // A hooks folder configured outside the tree (here: the repository's own config, standing in for the
        // developer's global core.hooksPath) is overridden as well.
        var marker = InstallTreeHooks();
        var outside = Path.Combine(repo.Root, "outside hooks");
        Directory.CreateDirectory(outside);
        foreach (var hook in Directory.EnumerateFiles(Path.Combine(repo.Path, ".githooks")))
            File.Copy(hook, Path.Combine(outside, Path.GetFileName(hook)));
        repo.Git("config", "core.hooksPath", outside);

        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        await provider.CommitAllAsync(ws, "change", CancellationToken.None);

        Assert.False(File.Exists(marker), "a hook ran: " + (File.Exists(marker) ? File.ReadAllText(marker) : ""));
    }

    [Fact]
    public async Task A_rewritten_git_file_fails_the_commit_and_touches_nothing_else()
    {
        var victim = NewRepo("victim.txt");
        var victimHead = victim.Git("rev-parse", "HEAD");
        var ws = await CreateRun1Async();
        var runHead = repo.Git("rev-parse", Branch);

        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "evil.txt"), "evil\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "evil", CancellationToken.None));

        Assert.Contains("workspace tampered", ex.Message);
        Assert.Equal(victimHead, victim.Git("rev-parse", "HEAD"));
        Assert.Equal("", victim.Git("diff", "--cached", "--name-only"));
        Assert.Equal(runHead, repo.Git("rev-parse", Branch));
        Assert.Equal("", TempRepo.Run(repo.Path, "--git-dir=" + ws.GitDir, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task A_git_file_replaced_by_a_folder_fails_the_commit()
    {
        var ws = await CreateRun1Async();
        File.Delete(Path.Combine(ws.Path, ".git"));
        Directory.CreateDirectory(Path.Combine(ws.Path, ".git"));
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "evil", CancellationToken.None));

        Assert.Equal("workspace tampered: the worktree's .git file was changed.", ex.Message);
    }

    [Fact]
    public async Task Changed_files_ignores_a_rewritten_git_file()
    {
        var victim = NewRepo("victim.txt");
        victim.WriteFile("victim-untracked.txt", "victim\n");
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        // The rewrite is effective: a git that follows the .git file now compares against the victim.
        Assert.Contains("victim.txt", TempRepo.Run(ws.Path, "status", "--porcelain"));

        var changed = await provider.ChangedFilesAsync(ws, CancellationToken.None);

        Assert.Equal(["a.txt"], changed);
    }

    [Fact]
    public async Task Remove_deletes_the_folder_and_keeps_the_branch()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "untracked.txt"), "x\n");

        await provider.RemoveAsync(repo.Path, ws.Path, CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
    }

    [Fact]
    public async Task Remove_of_a_missing_folder_is_not_an_error()
    {
        var ws = await CreateRun1Async();
        TempRepo.DeleteFolder(ws.Path);

        await provider.RemoveAsync(repo.Path, ws.Path, CancellationToken.None);

        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
    }

    [Fact]
    public async Task Cancelling_during_a_git_command_throws_and_leaves_no_git_process()
    {
        // A stand-in for git that never finishes: cmd.exe runs a PowerShell child that records its pid and sleeps.
        var fakeDir = Path.Combine(repo.Root, "slow git");
        Directory.CreateDirectory(fakeDir);
        var pidFile = Path.Combine(fakeDir, "pid.txt");
        var fakeGit = Path.Combine(fakeDir, "slow-git.cmd");
        File.WriteAllText(fakeGit,
            "@echo off\r\n" +
            "powershell.exe -NoProfile -NonInteractive -Command \"Set-Content -LiteralPath '%~dp0pid.txt' -Value $PID; Start-Sleep -Seconds 60\"\r\n");

        var slowProvider = new GitWorkspaceProvider(fakeGit);
        using var cts = new CancellationTokenSource();
        var create = slowProvider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-1"), Branch, cts.Token);
        int? pid = null;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (pid is null && DateTime.UtcNow < deadline && !create.IsCompleted)
            {
                await Task.Delay(100);
                if (File.Exists(pidFile) && int.TryParse(ReadShared(pidFile).Trim(), out var p)) pid = p;
            }
            Assert.False(create.IsCompleted, "the fake git finished early: " + create.Exception?.GetBaseException().Message);
            Assert.NotNull(pid);

            var stopwatch = Stopwatch.StartNew();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => create.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));

            Assert.True(await ExitsWithinAsync(pid.Value, TimeSpan.FromSeconds(2)), $"process {pid} still alive");
        }
        finally
        {
            cts.Cancel();
            if (pid is not null) KillIfAlive(pid.Value);
        }
    }

    [Fact]
    public async Task Two_creates_on_the_same_repository_at_once_both_succeed()
    {
        var first = provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-1"), "cfactory/run-1", CancellationToken.None);
        var second = provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-2"), "cfactory/run-2", CancellationToken.None);

        var created = await Task.WhenAll(first, second);

        Assert.All(created, ws => Assert.True(File.Exists(Path.Combine(ws.Path, "a.txt"))));
        Assert.Contains("cfactory/run-1", repo.Git("branch", "--list"));
        Assert.Contains("cfactory/run-2", repo.Git("branch", "--list"));
    }

    /// <summary>Rewrites the worktree's .git file (git marks it hidden) to point at another repository.</summary>
    private static void PointGitFileAt(Workspace ws, TempRepo victim)
    {
        var gitFile = Path.Combine(ws.Path, ".git");
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.WriteAllText(gitFile, $"gitdir: {victim.Path.Replace('\\', '/')}/.git\n");
    }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (IOException)
        {
            return "";
        }
    }

    private static async Task<bool> ExitsWithinAsync(int pid, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (IsAlive(pid))
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static void KillIfAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }
}
