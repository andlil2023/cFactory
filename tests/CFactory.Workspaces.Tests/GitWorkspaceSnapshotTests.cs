using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class GitWorkspaceSnapshotTests : GitWorkspaceTestBase
{

    [Fact]
    public async Task Committed_snapshot_ignores_live_edits_and_attributes_and_preserves_bom_names()
    {
        var ws = await CreateRun1Async();
        var baseline = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "committed change\n");
        File.WriteAllText(Path.Combine(ws.Path, "\uFEFFfirst.txt"), "bom filename\n");
        TempRepo.Run(ws.Path, "add", "-A");
        TempRepo.Run(ws.Path, "commit", "-m", "candidate");
        var candidate = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        ws = ws with { BaseCommit = baseline };
        var diff = await provider.DiffAtCommitAsync(ws, candidate, CancellationToken.None);
        var paths = await provider.ChangedFilesAtCommitAsync(ws, candidate, CancellationToken.None);
        Assert.Contains("+committed change", diff);
        Assert.Contains("\uFEFFfirst.txt", paths);
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "staged change\n");
        TempRepo.Run(ws.Path, "add", "a.txt");
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "unstaged change\n");
        File.WriteAllText(Path.Combine(ws.Path, "new.txt"), "untracked\n");
        File.WriteAllText(Path.Combine(ws.Path, ".gitattributes"), "* -diff\n");
        Assert.Equal(diff, await provider.DiffAtCommitAsync(ws, candidate, CancellationToken.None));
        Assert.Equal(paths, await provider.ChangedFilesAtCommitAsync(ws, candidate, CancellationToken.None));
    }

    [Fact]
    public async Task Committed_name_output_preserves_a_leading_bom_character()
    {
        var ws = await CreateRun1Async();
        var baseline = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(ws.Path, "\uFEFFfirst.txt"), "content\n");
        TempRepo.Run(ws.Path, "add", "-A");
        TempRepo.Run(ws.Path, "commit", "-m", "bom filename");
        var candidate = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        Assert.Equal(new[] { "\uFEFFfirst.txt" }, await provider.ChangedFilesAtCommitAsync(ws with { BaseCommit = baseline }, candidate, CancellationToken.None));
    }

    [Fact]
    public async Task Committed_gitlink_pointer_is_in_both_snapshot_reads_even_if_config_hides_submodules()
    {
        var ws = await CreateRun1Async();
        var first = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        TempRepo.Run(ws.Path, "update-index", "--add", "--cacheinfo", $"160000,{first},module");
        TempRepo.Run(ws.Path, "commit", "-m", "gitlink");
        var baseline = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        TempRepo.Run(ws.Path, "update-index", "--cacheinfo", $"160000,{baseline},module");
        TempRepo.Run(ws.Path, "commit", "-m", "pointer");
        var candidate = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        repo.Git("config", "diff.ignoreSubmodules", "all");
        ws = ws with { BaseCommit = baseline };
        Assert.Equal(new[] { "module" }, await provider.ChangedFilesAtCommitAsync(ws, candidate, CancellationToken.None));
        var patch = await provider.DiffAtCommitAsync(ws, candidate, CancellationToken.None);
        Assert.Contains("-Subproject commit " + first, patch);
        Assert.Contains("+Subproject commit " + baseline, patch);
    }

    [Fact]
    public async Task Checkpoint_tracks_untracked_content_without_changing_index_or_head()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "staged\n");
        TempRepo.Run(ws.Path, "add", "a.txt");
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "working\n");
        var untracked = Path.Combine(ws.Path, "new.txt");
        File.WriteAllText(untracked, "one\n");
        var index = File.ReadAllBytes(Path.Combine(ws.GitDir, "index"));
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD");
        var first = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        await provider.ValidateCheckpointAsync(ws, first, CancellationToken.None);
        File.WriteAllText(untracked, "two\n");
        var second = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        Assert.NotEqual(first.Tree, second.Tree);
        var ex = await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, first, CancellationToken.None));
        Assert.Contains("stale", ex.Message);
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(ws.GitDir, "index")));
        Assert.Equal(head, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
        Assert.Equal("working\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
        Assert.Equal("two\n", File.ReadAllText(untracked));
    }

    [Fact]
    public async Task Checkpoint_detects_worktree_bytes_even_when_git_normalizes_them()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitattributes"), "a.txt text eol=lf\n");
        var file = Path.Combine(ws.Path, "a.txt");
        File.WriteAllText(file, "one\n");
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        File.WriteAllText(file, "one\r\n");
        var changed = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        Assert.Equal(checkpoint.Tree, changed.Tree);
        Assert.NotEqual(checkpoint.Content, changed.Content);
        Assert.Contains("stale", (await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None))).Message);
        Assert.Equal("one\r\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Handoff_commit_refuses_changed_untracked_bytes_even_when_git_normalizes_them()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitattributes"), "new.txt text eol=lf\n");
        var file = Path.Combine(ws.Path, "new.txt");
        File.WriteAllText(file, "one\n");
        var checkpoint = await provider.ProbeCheckpointAsync(ws, default);
        var index = File.ReadAllBytes(Path.Combine(ws.GitDir, "index"));
        File.WriteAllText(file, "one\r\n");
        Assert.Equal(checkpoint.Tree, (await provider.ProbeCheckpointAsync(ws, default)).Tree);
        await ThrowsWorkspaceAsync(() => provider.CommitCheckpointAsync(ws, checkpoint, "handoff", default));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(ws.GitDir, "index")));
        Assert.Equal(checkpoint.Head, TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim());
        Assert.Equal("one\r\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Checkpoint_hashes_leading_bom_filename_without_stripping_it()
    {
        var ws = await CreateRun1Async();
        TempRepo.Run(ws.Path, "rm", "a.txt");
        var attributes = Path.Combine(repo.Root, "attributes");
        File.WriteAllText(attributes, "* text eol=lf\n");
        repo.Git("config", "core.attributesFile", attributes);
        var file = Path.Combine(ws.Path, "\uFEFFfirst.txt");
        File.WriteAllText(file, "one\n");
        TempRepo.Run(ws.Path, "add", "\uFEFFfirst.txt");
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        File.WriteAllText(file, "one\r\n");
        var changed = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        Assert.Equal(checkpoint.Tree, changed.Tree);
        Assert.NotEqual(checkpoint.Content, changed.Content);
        Assert.Contains("stale", (await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None))).Message);
        Assert.Equal("one\r\n", File.ReadAllText(file));
    }

    [Fact]
    public async Task Checkpoint_refuses_fifo_without_waiting_for_a_writer()
    {
        if (!OperatingSystem.IsLinux()) return;
        var ws = await CreateRun1Async();
        var index = File.ReadAllBytes(Path.Combine(ws.GitDir, "index"));
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD");
        var file = Path.Combine(ws.Path, "a.txt");
        File.Delete(file);
        using var process = Process.Start(new ProcessStartInfo("mkfifo") { ArgumentList = { file }, UseShellExecute = false })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ex = await ThrowsWorkspaceAsync(() => provider.ProbeCheckpointAsync(ws, cts.Token));
        Assert.Contains("unsupported", ex.Message);
        Assert.Empty(Directory.GetFiles(ws.GitDir, "cfactory-checkpoint-index-*"));
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(ws.GitDir, "index")));
        Assert.Equal(head, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Checkpoint_tracks_force_added_ignored_file_without_changing_index()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitignore"), "ignored.txt\n");
        var file = Path.Combine(ws.Path, "ignored.txt");
        File.WriteAllText(file, "one");
        TempRepo.Run(ws.Path, "add", "-f", "ignored.txt");
        var index = File.ReadAllBytes(Path.Combine(ws.GitDir, "index"));
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        File.WriteAllText(file, "two");
        Assert.Contains("stale", (await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None))).Message);
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(ws.GitDir, "index")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(".lock")]
    public async Task Temporary_index_cleanup_waits_for_windows_handle_release(string suffix)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(repo.Root, "cfactory-checkpoint-index-test" + suffix);
        Task cleanup;
        using (var handle = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            cleanup = GitWorkspaceProvider.DeleteTemporaryIndexFileAsync(path);
            // The first delete encountered a sharing violation rather than escaping as an IOException.
            Assert.False(cleanup.IsCompleted);
            Assert.True(File.Exists(path));
        }
        await cleanup.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(File.Exists(path));
        // Missing files remain a successful no-op.
        await GitWorkspaceProvider.DeleteTemporaryIndexFileAsync(path);
    }

    [Fact]
    public async Task Cancelled_checkpoint_removes_temporary_index_and_lock()
    {
        var ws = await CreateRun1Async();
        var marker = Path.Combine(repo.Root, "filter-ready").Replace('\\', '/');
        repo.Git("config", "filter.cfwait.clean", $"sh -c 'echo ready > \"{marker}\"; sleep 30; cat'");
        File.WriteAllText(Path.Combine(ws.Path, ".gitattributes"), "a.txt filter=cfwait\n");
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        var indexPath = Path.Combine(ws.GitDir, "index");
        var index = File.ReadAllBytes(indexPath);
        var originalAttributes = File.GetAttributes(indexPath);
        File.SetAttributes(indexPath, originalAttributes | FileAttributes.ReadOnly);
        var attributes = File.GetAttributes(indexPath);
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD");
        using var cts = new CancellationTokenSource();
        var probe = provider.ProbeCheckpointAsync(ws, cts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while ((!File.Exists(marker) || !Directory.GetFiles(ws.GitDir, "cfactory-checkpoint-index-*.lock").Any()) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.True(File.Exists(marker), "filter did not start");
            Assert.NotEmpty(Directory.GetFiles(ws.GitDir, "cfactory-checkpoint-index-*.lock"));
        }
        finally { cts.Cancel(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe);
        Assert.Empty(Directory.GetFiles(ws.GitDir, "cfactory-checkpoint-index-*"));
        Assert.Equal(index, File.ReadAllBytes(indexPath));
        Assert.Equal(attributes, File.GetAttributes(indexPath));
        File.SetAttributes(indexPath, originalAttributes);
        Assert.Equal(head, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
    }

    [Fact]
    public async Task Checkpoint_accepts_same_named_tag_on_the_registered_branch()
    {
        var ws = await CreateRun1Async();
        TempRepo.Run(ws.Path, "tag", Branch);
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        await provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None);
        Assert.Equal("refs/heads/" + Branch, checkpoint.Branch);
    }

    [Fact]
    public async Task Checkpoint_refuses_a_different_branch_even_at_the_same_commit_and_tree()
    {
        var ws = await CreateRun1Async();
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        TempRepo.Run(ws.Path, "checkout", "-b", "other-branch");
        Assert.Equal(checkpoint.Head, TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim());
        var ex = await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None));
        Assert.Contains("branch", ex.Message);
        Assert.Equal("other-branch", TempRepo.Run(ws.Path, "branch", "--show-current").Trim());
    }

    [Fact]
    public async Task Checkpoint_refuses_tampering_and_missing_registration()
    {
        var ws = await CreateRun1Async();
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        // Git marks the worktree's .git file hidden on Windows; clear that before rewriting it.
        File.SetAttributes(Path.Combine(ws.Path, ".git"), FileAttributes.Normal);
        File.WriteAllText(Path.Combine(ws.Path, ".git"), "tampered");
        var ex = await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None));
        Assert.Contains("tampered", ex.Message);
        File.WriteAllText(Path.Combine(ws.Path, ".git"), ws.GitFileContent);
        File.Delete(Path.Combine(ws.GitDir, "gitdir"));
        ex = await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None));
        Assert.Contains("registration", ex.Message);
    }

    [Fact]
    public async Task Checkpoint_refuses_an_advanced_head_even_when_contents_match()
    {
        var ws = await CreateRun1Async();
        var checkpoint = await provider.ProbeCheckpointAsync(ws, CancellationToken.None);
        TempRepo.Run(ws.Path, "commit", "--allow-empty", "-m", "advance");
        var advanced = TempRepo.Run(ws.Path, "rev-parse", "HEAD");
        var ex = await ThrowsWorkspaceAsync(() => provider.ValidateCheckpointAsync(ws, checkpoint, CancellationToken.None));
        Assert.Contains("stale", ex.Message);
        Assert.Equal(advanced, TempRepo.Run(ws.Path, "rev-parse", "HEAD"));
    }

}

