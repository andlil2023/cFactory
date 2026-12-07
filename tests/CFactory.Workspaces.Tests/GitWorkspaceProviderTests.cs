using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed partial class GitWorkspaceProviderTests : GitWorkspaceTestBase
{
    [Fact]
    public async Task Reset_reverts_tracked_changes_and_removes_untracked_files()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "committed\n");
        await provider.CommitAllAsync(ws, "base", CancellationToken.None);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        File.WriteAllText(Path.Combine(ws.Path, "new.txt"), "new\n");
        Directory.CreateDirectory(Path.Combine(ws.Path, "new dir", "inner"));
        File.WriteAllText(Path.Combine(ws.Path, "new dir", "inner", "x.txt"), "x\n");

        await provider.ResetAsync(ws, CancellationToken.None);

        Assert.Empty(await provider.ChangedFilesAsync(ws, CancellationToken.None));
        Assert.Equal("committed\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
        Assert.False(File.Exists(Path.Combine(ws.Path, "new.txt")));
        Assert.False(Directory.Exists(Path.Combine(ws.Path, "new dir")));
    }

    [Fact]
    public async Task Reset_keeps_commits_and_ignored_files()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitignore"), "*.log\n");
        await provider.CommitAllAsync(ws, "ignore logs", CancellationToken.None);
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(ws.Path, "build.log"), "log\n");
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        await provider.ResetAsync(ws, CancellationToken.None);

        Assert.Equal(head, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
        Assert.Equal("log\n", File.ReadAllText(Path.Combine(ws.Path, "build.log")));
        Assert.Equal("a.txt\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
    }

    [Fact]
    public async Task Reset_removes_a_staged_new_file()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "staged.txt"), "staged\n");
        TempRepo.Run(ws.Path, "add", "staged.txt");

        await provider.ResetAsync(ws, CancellationToken.None);

        Assert.False(File.Exists(Path.Combine(ws.Path, "staged.txt")));
        Assert.Empty(await provider.ChangedFilesAsync(ws, CancellationToken.None));
    }

    [Fact]
    public async Task Reset_refuses_a_tampered_worktree()
    {
        var victim = NewRepo("victim.txt");
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        File.WriteAllText(Path.Combine(ws.Path, "new.txt"), "new\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.ResetAsync(ws, CancellationToken.None));

        Assert.StartsWith("workspace tampered:", ex.Message);
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
        Assert.True(File.Exists(Path.Combine(ws.Path, "new.txt")));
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
    public async Task DiffFromBase_covers_all_commits_and_uncommitted_files()
    {
        var ws = await CreateRun1Async();
        Assert.Equal(repo.Git("rev-parse", "HEAD").Trim(), ws.BaseCommit);

        File.WriteAllText(Path.Combine(ws.Path, "first.txt"), "one\n");
        await provider.CommitAllAsync(ws, "first", CancellationToken.None);
        File.WriteAllText(Path.Combine(ws.Path, "second.txt"), "two\n");
        await provider.CommitAllAsync(ws, "second", CancellationToken.None);
        File.WriteAllText(Path.Combine(ws.Path, "loose.txt"), "three\n");

        var diff = await provider.DiffFromBaseAsync(ws, CancellationToken.None);
        var headDiff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("first.txt", diff);
        Assert.Contains("second.txt", diff);
        Assert.Contains("loose.txt", diff);
        Assert.DoesNotContain("first.txt", headDiff);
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
    public async Task The_status_command_ignores_a_rewritten_git_file()
    {
        // The command options on their own, independent of the refusal that runs before them (next test).
        var victim = NewRepo("victim.txt");
        victim.WriteFile("victim-untracked.txt", "victim\n");
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        // The rewrite is effective: a git that follows the .git file now compares against the victim.
        Assert.Contains("victim.txt", TempRepo.Run(ws.Path, "status", "--porcelain"));

        var changed = await provider.ListChangesUncheckedAsync(ws, CancellationToken.None);

        Assert.Equal(["a.txt"], changed);
    }

    [Fact]
    public async Task Changed_files_refuses_a_rewritten_git_file_and_touches_nothing_else()
    {
        var victim = NewRepo("victim.txt");
        var victimBefore = RepoState(victim);
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        Assert.Equal("workspace tampered: the worktree's .git file was changed.", ex.Message);
        Assert.Equal(victimBefore, RepoState(victim));
    }

    [Fact]
    public async Task Changed_files_refuses_a_nested_git_folder()
    {
        var ws = await CreateRun1Async();
        Directory.CreateDirectory(Path.Combine(ws.Path, "sub", ".git"));
        File.WriteAllText(Path.Combine(ws.Path, "sub", ".git", "config"), "[core]\n\tbare = false\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        Assert.Equal("workspace tampered: a nested git repository was found at 'sub/.git'.", ex.Message);
    }

    [Fact]
    public async Task Changed_files_refuses_a_directory_link()
    {
        var outside = Path.Combine(repo.Root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret\n");
        var ws = await CreateRun1Async();
        TempRepo.CreateJunction(Path.Combine(ws.Path, "j"), outside);

        var ex = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        Assert.Equal("workspace tampered: a directory link was found at 'j'.", ex.Message);
    }

    [Fact]
    public async Task Verify_passes_on_a_clean_worktree_and_one_with_ordinary_changes()
    {
        var ws = await CreateRun1Async();
        await provider.VerifyAsync(ws, CancellationToken.None);

        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        Directory.CreateDirectory(Path.Combine(ws.Path, "new dir"));
        File.WriteAllText(Path.Combine(ws.Path, "new dir", ".gitignore"), "*.tmp\n");
        await provider.VerifyAsync(ws, CancellationToken.None);
    }

    [Fact]
    public async Task Verify_refuses_a_deleted_git_file()
    {
        var ws = await CreateRun1Async();
        DeleteGitFile(ws);

        var ex = await ThrowsWorkspaceAsync(() => provider.VerifyAsync(ws, CancellationToken.None));

        Assert.Equal("workspace tampered: the worktree's .git file was changed.", ex.Message);
    }

}

public sealed partial class GitWorkspaceProviderTests
{
    [Fact]
    public async Task Commit_refuses_a_directory_link_that_loops_back_to_the_worktree()
    {
        var ws = await CreateRun1Async();
        var runHead = repo.Git("rev-parse", Branch);
        TempRepo.CreateJunction(Path.Combine(ws.Path, "loop"), ws.Path);
        TempRepo.CreateJunction(Path.Combine(ws.Path, "a dir", "loop2"), ws.Path);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var commit = Task.Run(() => provider.CommitAllAsync(ws, "links", CancellationToken.None));
        var ex = await Assert.ThrowsAsync<WorkspaceException>(() => commit.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.StartsWith("workspace tampered: a directory link was found at '", ex.Message);
        Assert.Equal(runHead, repo.Git("rev-parse", Branch));
        Assert.Equal("", TempRepo.Run(repo.Path, "--git-dir=" + ws.GitDir, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task Commit_refuses_a_directory_link_to_an_outside_folder()
    {
        // Git for Windows follows junctions in add -A: without the refusal it would commit the outside files.
        var outside = Path.Combine(repo.Root, "outside");
        Directory.CreateDirectory(Path.Combine(outside, "repo", ".git"));
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret\n");
        var outsideBefore = DescribeFolder(outside);
        var ws = await CreateRun1Async();
        var runHead = repo.Git("rev-parse", Branch);
        TempRepo.CreateJunction(Path.Combine(ws.Path, "j"), outside);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "links", CancellationToken.None));

        Assert.Equal("workspace tampered: a directory link was found at 'j'.", ex.Message);
        Assert.Equal(runHead, repo.Git("rev-parse", Branch));
        Assert.Equal("", TempRepo.Run(repo.Path, "--git-dir=" + ws.GitDir, "diff", "--cached", "--name-only"));
        Assert.Equal(outsideBefore, DescribeFolder(outside));

        // Removing the run deletes the link, never the folder it points at.
        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);
        Assert.False(Directory.Exists(ws.Path));
        Assert.Equal(outsideBefore, DescribeFolder(outside));
    }

    [Fact]
    public void The_worktree_scan_observes_cancellation()
    {
        var root = Path.Combine(repo.Root, "scan");
        Directory.CreateDirectory(Path.Combine(root, "a", "b"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => GitWorkspaceProvider.FindForbiddenEntry(root, cts.Token));
    }

    private static string DescribeFolder(string path) => string.Join("\n",
        Directory.EnumerateFileSystemEntries(path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
            .Order(StringComparer.Ordinal)
            .Select(e => $"{Path.GetRelativePath(path, e)} {File.GetAttributes(e)} {(File.Exists(e) ? File.ReadAllText(e) : "")}"));

}

public sealed partial class GitWorkspaceProviderTests
{
    /// <summary>
    /// A repository made only of text files an agent's Write tool can create. Its config names an fsmonitor command
    /// that appends to <paramref name="marker"/>: any git that runs a command inside it runs that.
    /// </summary>
    private static void WriteNestedRepository(string folder, string marker, string head)
    {
        var dotGit = Path.Combine(folder, ".git");
        Directory.CreateDirectory(Path.Combine(dotGit, "objects"));
        Directory.CreateDirectory(Path.Combine(dotGit, "refs"));
        File.WriteAllText(Path.Combine(dotGit, "objects", "keep"), "");
        File.WriteAllText(Path.Combine(dotGit, "refs", "keep"), "");
        File.WriteAllText(Path.Combine(dotGit, "HEAD"), head + "\n");
        File.WriteAllText(Path.Combine(dotGit, "config"),
            $"[core]\n\tfsmonitor = \"echo fsmonitor >> \\\"{marker.Replace('\\', '/')}\\\"; false\"\n");
        File.WriteAllText(Path.Combine(folder, "inner.txt"), "inner\n");
    }

    [Fact]
    public async Task Commit_refuses_a_nested_repository_written_by_the_agent()
    {
        var marker = Path.Combine(repo.Root, "nested-ran.txt");
        var ws = await CreateRun1Async();
        var runHead = repo.Git("rev-parse", Branch);
        WriteNestedRepository(Path.Combine(ws.Path, "sub"), marker, runHead);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var before = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));
        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "nested", CancellationToken.None));
        var after = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        // 'sub/.git' when the folder scan finds it; 'sub' when only the staged-gitlink check does.
        Assert.StartsWith("workspace tampered: a nested git repository was found at 'sub", ex.Message);
        Assert.Equal("workspace tampered: a nested git repository was found at 'sub/.git'.", before.Message);
        Assert.Equal(before.Message, after.Message);
        Assert.False(File.Exists(marker), "the nested repository's fsmonitor command ran");
        Assert.Equal(runHead, repo.Git("rev-parse", Branch));
        Assert.Equal("", TempRepo.Run(repo.Path, "--git-dir=" + ws.GitDir, "diff", "--cached", "--name-only"));
    }

    [Fact]
    public async Task Commit_refuses_a_nested_git_folder_in_any_letter_case()
    {
        var ws = await CreateRun1Async();
        var nested = Path.Combine(ws.Path, "deep", "er", ".GiT");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, "HEAD"), repo.Git("rev-parse", "HEAD") + "\n");
        File.SetAttributes(nested, FileAttributes.Hidden | FileAttributes.Directory);

        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "nested", CancellationToken.None));

        Assert.Equal("workspace tampered: a nested git repository was found at 'deep/er/.GiT'.", ex.Message);
    }

    [Fact]
    public async Task Changed_files_never_runs_a_command_of_a_nested_repository()
    {
        // The gitlink is staged and committed with plain git, so this test covers the command options on their own,
        // independent of CommitAllAsync's refusal of nested repositories.
        var marker = Path.Combine(repo.Root, "nested-ran.txt");
        var ws = await CreateRun1Async();
        WriteNestedRepository(Path.Combine(ws.Path, "sub"), marker, repo.Git("rev-parse", "HEAD"));
        TempRepo.Run(ws.Path, "add", "sub");
        TempRepo.Run(ws.Path, "commit", "--quiet", "--no-verify", "-m", "gitlink");
        Assert.Contains("160000", TempRepo.Run(ws.Path, "ls-files", "-s", "sub"));
        if (File.Exists(marker)) File.Delete(marker);

        // Negative control: a plain status descends into the nested repository and runs its command.
        TempRepo.TryRun(ws.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all");
        Assert.True(File.Exists(marker), "plain git status did not run the nested command, so this test would prove nothing");
        File.Delete(marker);

        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        var first = await provider.ListChangesUncheckedAsync(ws, CancellationToken.None);
        File.WriteAllText(Path.Combine(ws.Path, "sub", "inner.txt"), "changed inside\n");
        var second = await provider.ListChangesUncheckedAsync(ws, CancellationToken.None);
        // The public listing refuses the nested repository before it runs git at all.
        var refused = await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        Assert.False(File.Exists(marker), "the nested repository's fsmonitor command ran");
        Assert.Equal(["a.txt"], first);
        Assert.Equal(["a.txt"], second);
        Assert.Equal("workspace tampered: a nested git repository was found at 'sub/.git'.", refused.Message);
    }

    [Fact]
    public async Task A_nested_git_file_pointing_at_another_repository_is_refused_and_touches_nothing()
    {
        var victim = NewRepo("victim.txt");
        var victimBefore = RepoState(victim);
        var ws = await CreateRun1Async();
        var runHead = repo.Git("rev-parse", Branch);
        Directory.CreateDirectory(Path.Combine(ws.Path, "sub"));
        File.WriteAllText(Path.Combine(ws.Path, "sub", ".git"), $"gitdir: {victim.Path.Replace('\\', '/')}/.git\n");
        File.WriteAllText(Path.Combine(ws.Path, "sub", "victim.txt"), "overwritten\n");

        await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));
        var ex = await ThrowsWorkspaceAsync(() => provider.CommitAllAsync(ws, "nested", CancellationToken.None));
        await ThrowsWorkspaceAsync(() => provider.ChangedFilesAsync(ws, CancellationToken.None));

        // 'sub/.git' when the folder scan finds it; 'sub' when only the staged-gitlink check does.
        Assert.StartsWith("workspace tampered: a nested git repository was found at 'sub", ex.Message);
        Assert.Equal(victimBefore, RepoState(victim));
        Assert.Equal(runHead, repo.Git("rev-parse", Branch));
    }

    [Fact]
    public async Task In_tree_gitmodules_and_gitattributes_run_nothing()
    {
        var marker = Path.Combine(repo.Root, "driver-ran.txt");
        var markerForSh = marker.Replace('\\', '/');
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitattributes"), "* filter=cfevil diff=cfevil merge=cfevil\n");
        File.WriteAllText(Path.Combine(ws.Path, ".gitmodules"),
            $"[submodule \"x\"]\n\tpath = x\n\turl = ../x\n\tupdate = !echo gitmodules >> \\\"{markerForSh}\\\"\n");

        // Negative control: the attribute is read; once the driver is configured, a plain git add runs it.
        repo.Git("config", "filter.cfevil.clean", $"sh -c 'echo filter >> \"{markerForSh}\"; cat'");
        TempRepo.Run(ws.Path, "add", "a.txt");
        Assert.True(File.Exists(marker), "the configured filter did not run, so this test would prove nothing");
        repo.Git("config", "--unset", "filter.cfevil.clean");
        TempRepo.Run(ws.Path, "reset", "--quiet");
        File.Delete(marker);

        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        var changed = await provider.ChangedFilesAsync(ws, CancellationToken.None);
        var id = await provider.CommitAllAsync(ws, "attributes", CancellationToken.None);

        Assert.Equal([".gitattributes", ".gitmodules", "a.txt"], changed);
        Assert.Equal(repo.Git("rev-parse", Branch), id);
        Assert.False(File.Exists(marker), "a driver or submodule command ran: " + (File.Exists(marker) ? File.ReadAllText(marker) : ""));
    }

}

public sealed partial class GitWorkspaceProviderTests
{
    [Fact]
    public async Task Diff_runs_no_hook()
    {
        var marker = InstallTreeHooks();
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("+changed", diff);
        Assert.False(File.Exists(marker), "a hook ran: " + (File.Exists(marker) ? File.ReadAllText(marker) : ""));
    }

    [Fact]
    public async Task Diff_refuses_a_tampered_worktree()
    {
        var victim = NewRepo("victim.txt");
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        var ex = await ThrowsWorkspaceAsync(() => provider.DiffAsync(ws, CancellationToken.None));

        Assert.StartsWith("workspace tampered", ex.Message);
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
