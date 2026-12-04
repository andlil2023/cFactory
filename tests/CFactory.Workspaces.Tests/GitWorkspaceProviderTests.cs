using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class GitWorkspaceProviderTests : IDisposable
{
    private const string Branch = "cfactory/run-1";

    private readonly TempRepo repo = new();
    private readonly List<TempRepo> otherRepos = [];
    private readonly GitWorkspaceProvider provider = new();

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
        Assert.Contains("locked cfactory run", repo.Git("worktree", "list", "--porcelain"));

        Assert.Equal(headBefore, repo.Git("rev-parse", "HEAD"));
        Assert.Equal(symbolicHeadBefore, repo.Git("symbolic-ref", "HEAD"));
        Assert.Equal(statusBefore, repo.Git("status", "--porcelain"));
    }

    [Fact]
    public async Task Create_from_a_commit_behind_the_base_branch_starts_the_branch_there_and_reopen_keeps_it()
    {
        var old = repo.Git("rev-parse", "HEAD").Trim();
        File.WriteAllText(Path.Combine(repo.Path, "later.txt"), "later\n");
        repo.Git("add", "later.txt");
        repo.Git("commit", "--quiet", "-m", "later");
        Assert.NotEqual(old, repo.Git("rev-parse", "main").Trim());

        var ws = await provider.CreateAsync(repo.Path, old, repo.WorktreePath("run-1"), Branch, CancellationToken.None);

        Assert.Equal(old, ws.BaseCommit);
        Assert.Equal(old, repo.Git("rev-parse", Branch).Trim());
        Assert.Equal(old, TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim());
        Assert.False(File.Exists(Path.Combine(ws.Path, "later.txt")));

        var reopened = await provider.OpenAsync(repo.Path, old, ws.Path, Branch, CancellationToken.None);
        Assert.Equal(old, reopened.BaseCommit);
    }

    [Fact]
    public async Task Candidate_requires_clean_matching_commit_and_branch()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        Task Validate() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        await Validate();
        var file = Path.Combine(ws.Path, "a.txt");
        var time = File.GetLastWriteTimeUtc(file);
        File.WriteAllText(file, "b.txt\n");
        File.SetLastWriteTimeUtc(file, time);
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "add", "a.txt");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "reset", "--hard", "HEAD");
        File.WriteAllText(Path.Combine(ws.Path, "new.txt"), "new");
        await ThrowsWorkspaceAsync(Validate);
        File.Delete(Path.Combine(ws.Path, "new.txt"));
        TempRepo.Run(ws.Path, "update-index", "--assume-unchanged", "a.txt");
        File.WriteAllText(file, "b.txt\n");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "update-index", "--no-assume-unchanged", "a.txt");
        TempRepo.Run(ws.Path, "reset", "--hard", "HEAD");
        TempRepo.Run(ws.Path, "update-index", "--skip-worktree", "a.txt");
        File.WriteAllText(file, "b.txt\n");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "update-index", "--no-skip-worktree", "a.txt");
        TempRepo.Run(ws.Path, "reset", "--hard", "HEAD");
        TempRepo.Run(ws.Path, "checkout", "-b", "other");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "checkout", Branch);
        TempRepo.Run(ws.Path, "commit", "--allow-empty", "-m", "advance");
        await ThrowsWorkspaceAsync(Validate);
    }

    [Fact]
    public async Task Candidate_refuses_registration_that_points_elsewhere()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        var registration = Path.Combine(ws.GitDir, "gitdir");
        var saved = File.ReadAllText(registration);
        try
        {
            File.WriteAllText(registration, Path.Combine(repo.Path, ".git"));
            await ThrowsWorkspaceAsync(() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None));
        }
        finally { File.WriteAllText(registration, saved); }
    }

    [Fact]
    public async Task Candidate_refuses_foreign_common_directory()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        var other = NewRepo("a.txt");
        other.Git("fetch", repo.Path, Branch);
        other.Git("branch", "-f", Branch, "FETCH_HEAD");
        var commonFile = Path.Combine(ws.GitDir, "commondir");
        var original = File.ReadAllText(commonFile);
        try
        {
            File.WriteAllText(commonFile, Path.Combine(other.Path, ".git"));
            Assert.Equal(head, TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim());
            await ThrowsWorkspaceAsync(() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None));
        }
        finally { File.WriteAllText(commonFile, original); }
    }

    [Fact]
    public async Task Candidate_refuses_replacement_commit_tree()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        repo.WriteFile("a.txt", "replacement\n");
        repo.Git("add", "a.txt");
        repo.Git("commit", "-m", "replacement");
        var replacement = repo.Git("rev-parse", "HEAD").Trim();
        repo.Git("replace", head, replacement);
        TempRepo.Run(ws.Path, "reset", "--hard", head);
        Assert.Equal("replacement\n", File.ReadAllText(Path.Combine(ws.Path, "a.txt")));
        await ThrowsWorkspaceAsync(() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None));
    }

    [Fact]
    public async Task Candidate_detects_gitlink_updates_and_blocking_ignored_ancestor()
    {
        repo.WriteFile(".gitignore", "blocked\n");
        repo.Git("add", ".gitignore");
        var first = repo.Git("rev-parse", "HEAD").Trim();
        repo.Git("update-index", "--add", "--cacheinfo", $"160000,{first},blocked/sub");
        repo.Git("commit", "-m", "link");
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        Task Validate() => provider.ValidateCandidateAsync(ws, head, CancellationToken.None);
        await Validate();
        TempRepo.Run(ws.Path, "update-index", "--cacheinfo", $"160000,{head},blocked/sub");
        await ThrowsWorkspaceAsync(Validate);
        TempRepo.Run(ws.Path, "reset", "--hard", "HEAD");
        if (Directory.Exists(Path.Combine(ws.Path, "blocked"))) Directory.Delete(Path.Combine(ws.Path, "blocked"), true);
        Assert.False(Directory.Exists(Path.Combine(ws.Path, "blocked", "sub")));
        await Validate();
        File.WriteAllText(Path.Combine(ws.Path, "blocked"), "obstacle");
        await ThrowsWorkspaceAsync(Validate);
    }

    [Fact]
    public async Task Candidate_distinguishes_case_sibling_from_alternate_spelling()
    {
        var ws = await CreateRun1Async();
        var head = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        var alternate = Path.Combine(Path.GetDirectoryName(ws.Path)!, "RUN-1");
        if (Directory.Exists(alternate))
        {
            await provider.ValidateCandidateAsync(ws with { Path = alternate }, head, CancellationToken.None);
            return;
        }
        Directory.CreateDirectory(alternate);
        foreach (var file in Directory.GetFiles(ws.Path))
            File.Copy(file, Path.Combine(alternate, Path.GetFileName(file)));
        await ThrowsWorkspaceAsync(() => provider.ValidateCandidateAsync(ws with { Path = alternate }, head, CancellationToken.None));
    }

    [Fact]
    public async Task Reopen_accepts_alternate_case_on_case_insensitive_filesystems()
    {
        var ws = await CreateRun1Async();
        var alternate = Path.Combine(Path.GetDirectoryName(ws.Path)!, "RUN-1");
        if (!Directory.Exists(alternate)) return; // A distinct spelling only on case-insensitive filesystems.

        var reopened = await provider.OpenAsync(repo.Path, "main", alternate, Branch, CancellationToken.None);
        Assert.Equal(alternate, reopened.Path);
        Assert.Equal(ws.GitDir, reopened.GitDir);
        Assert.Equal(ws.BaseCommit, reopened.BaseCommit);
    }

    [Fact]
    public async Task CommitExists_finds_commits_and_rejects_unknown_ones()
    {
        var head = repo.Git("rev-parse", "HEAD");
        Assert.True(await provider.CommitExistsAsync(repo.Path, head, CancellationToken.None));
        Assert.True(await provider.CommitExistsAsync(repo.Path, head[..7], CancellationToken.None));
        Assert.False(await provider.CommitExistsAsync(repo.Path, "deadbeefdeadbeef", CancellationToken.None));
        Assert.False(await provider.CommitExistsAsync(repo.Path, "--all", CancellationToken.None));
    }

    [Fact]
    public async Task CountLines_counts_text_changes_and_binary_files_as_zero()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "one\ntwo\nthree\n");
        File.WriteAllBytes(Path.Combine(ws.Path, "image.bin"), [0, 1, 2, 0, 255, 0, 3]);
        var sha = await provider.CommitAllAsync(ws, "change", CancellationToken.None);

        var counted = await provider.CountLinesAsync(ws, sha, CancellationToken.None);

        Assert.NotNull(counted);
        // a.txt had one line ("a.txt") and now has three; the binary file adds nothing.
        Assert.Equal(3, counted.Value.Added);
        Assert.Equal(1, counted.Value.Removed);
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

    [Fact]
    public async Task Remove_deletes_the_folder_and_keeps_the_branch()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "untracked.txt"), "x\n");

        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
    }

    [Fact]
    public async Task Remove_of_a_missing_folder_is_not_an_error()
    {
        var ws = await CreateRun1Async();
        TempRepo.DeleteFolder(ws.Path);

        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);

        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
    }

    [Fact]
    public async Task Removing_one_run_keeps_another_runs_registration_whose_git_file_was_deleted()
    {
        var runA = await CreateRun1Async();
        var runB = await provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-2"), "cfactory/run-2", CancellationToken.None);
        DeleteGitFile(runA);

        await provider.RemoveAsync(repo.Path, runB.Path, null, CancellationToken.None);

        Assert.False(Directory.Exists(runB.Path));
        Assert.True(Directory.Exists(runA.GitDir), "run A's git dir was pruned");
        // Put the .git file back, so that ChangedFilesAsync does not refuse run A as tampered.
        File.WriteAllText(Path.Combine(runA.Path, ".git"), runA.GitFileContent);
        File.WriteAllText(Path.Combine(runA.Path, "a.txt"), "changed\n");
        Assert.Equal(["a.txt"], await provider.ChangedFilesAsync(runA, CancellationToken.None));
    }

    [Fact]
    public async Task Remove_of_a_worktree_with_a_rewritten_git_file_removes_it_and_touches_nothing_else()
    {
        var victim = NewRepo("victim.txt");
        var victimBefore = RepoState(victim);
        var ws = await CreateRun1Async();
        PointGitFileAt(ws, victim);

        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.False(Directory.Exists(ws.GitDir));
        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
        Assert.Equal(victimBefore, RepoState(victim));
        Assert.True(File.Exists(Path.Combine(victim.Path, "victim.txt")));
    }

    [Fact]
    public async Task Remove_of_a_worktree_folder_replaced_by_a_link_deletes_only_the_link()
    {
        var ws = await CreateRun1Async();
        var outside = Path.Combine(repo.Root, "outside");
        Directory.CreateDirectory(outside);
        var keep = Path.Combine(outside, "read-only.txt");
        File.WriteAllText(keep, "keep\n");
        File.SetAttributes(keep, FileAttributes.ReadOnly);
        TempRepo.DeleteFolder(ws.Path);
        TempRepo.CreateJunction(ws.Path, outside);

        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.Equal("keep\n", File.ReadAllText(keep));
        Assert.True(File.GetAttributes(keep).HasFlag(FileAttributes.ReadOnly), "the read-only bit outside the tree was cleared");
        File.SetAttributes(keep, FileAttributes.Normal);
    }

    [Fact]
    public async Task Remove_finds_a_registration_written_with_relative_paths()
    {
        repo.Git("config", "worktree.useRelativePaths", "true");
        var ws = await CreateRun1Async();
        var registered = File.ReadAllText(Path.Combine(ws.GitDir, "gitdir")).Trim();
        Assert.False(Path.IsPathRooted(registered),
            $"git wrote an absolute gitdir ('{registered}'): this git does not support worktree.useRelativePaths (needs git 2.48 or later)");

        await provider.RemoveAsync(repo.Path, ws.Path, null, CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.False(Directory.Exists(ws.GitDir));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
    }

    [Fact]
    public async Task Remove_reports_an_unreadable_registration_as_a_workspace_error()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.GitDir, "gitdir"), "C:/bad\0path/.git\n");

        await ThrowsWorkspaceAsync(() =>
            provider.RemoveAsync(repo.Path, repo.WorktreePath("run-9"), null, CancellationToken.None));
    }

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

    [Fact]
    public async Task Remove_refuses_a_folder_that_is_not_a_worktree_of_the_repository()
    {
        var folder = repo.WorktreePath("run-1");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "keep.txt"), "mine");

        await ThrowsWorkspaceAsync(() => provider.RemoveAsync(repo.Path, folder, null, CancellationToken.None));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "keep.txt")));
    }

    /// <summary>
    /// A directory junction to the real worktree root, and run 1's worktree created through it. Git records the
    /// resolved path (the junction's target), so the path the factory stored never equals git's record.
    /// </summary>
    private async Task<(Workspace Workspace, string ThroughLink)> CreateRun1ThroughJunctionAsync()
    {
        var link = Path.Combine(repo.Root, "worktrees link");
        TempRepo.CreateJunction(link, repo.WorktreeRoot);
        var throughLink = Path.Combine(link, "run-1");
        var ws = await provider.CreateAsync(repo.Path, "main", throughLink, Branch, CancellationToken.None);
        var registered = File.ReadAllText(Path.Combine(ws.GitDir, "gitdir")).Trim();
        Assert.DoesNotContain("worktrees link", registered); // git recorded the junction path: this would prove nothing
        return (ws, throughLink);
    }

    [Fact]
    public async Task Remove_without_a_branch_cannot_find_a_worktree_created_through_a_junction()
    {
        var (ws, throughLink) = await CreateRun1ThroughJunctionAsync();

        await ThrowsWorkspaceAsync(() => provider.RemoveAsync(repo.Path, throughLink, null, CancellationToken.None));

        Assert.True(File.Exists(Path.Combine(throughLink, "a.txt")));
        Assert.True(Directory.Exists(ws.GitDir));
    }

    [Fact]
    public async Task Remove_finds_a_worktree_created_through_a_junction_by_its_branch()
    {
        var (ws, throughLink) = await CreateRun1ThroughJunctionAsync();
        var other = await provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-2"), "cfactory/run-2", CancellationToken.None);

        await provider.RemoveAsync(repo.Path, throughLink, Branch, CancellationToken.None);

        Assert.False(Directory.Exists(throughLink));
        Assert.False(Directory.Exists(repo.WorktreePath("run-1")));
        Assert.False(Directory.Exists(ws.GitDir));
        Assert.True(Directory.Exists(Path.Combine(repo.Root, "worktrees link")), "the junction itself was deleted");
        Assert.DoesNotContain("run-1", repo.Git("worktree", "list", "--porcelain"));
        Assert.Contains(Branch, repo.Git("branch", "--list", Branch));
        Assert.True(Directory.Exists(other.GitDir), "another run's registration was deleted");
        Assert.True(File.Exists(Path.Combine(other.Path, "a.txt")));
    }

    [Fact]
    public async Task Remove_refuses_a_branch_that_matches_no_registration()
    {
        var (ws, throughLink) = await CreateRun1ThroughJunctionAsync();

        await ThrowsWorkspaceAsync(() => provider.RemoveAsync(repo.Path, throughLink, "cfactory/run-9", CancellationToken.None));

        Assert.True(File.Exists(Path.Combine(throughLink, "a.txt")));
        Assert.True(Directory.Exists(ws.GitDir));
    }

    [Fact]
    public async Task Remove_refuses_when_two_registrations_are_on_the_branch()
    {
        var (ws, throughLink) = await CreateRun1ThroughJunctionAsync();
        var other = await provider.CreateAsync(repo.Path, "main", repo.WorktreePath("run-2"), "cfactory/run-2", CancellationToken.None);
        File.WriteAllText(Path.Combine(other.GitDir, "HEAD"), $"ref: refs/heads/{Branch}\n");

        await ThrowsWorkspaceAsync(() => provider.RemoveAsync(repo.Path, throughLink, Branch, CancellationToken.None));

        Assert.True(File.Exists(Path.Combine(throughLink, "a.txt")));
        Assert.True(Directory.Exists(ws.GitDir));
        Assert.True(Directory.Exists(other.GitDir));
        Assert.True(File.Exists(Path.Combine(other.Path, "a.txt")));
    }

    /// <summary>Moves run 1's worktree to another folder with git itself; returns the new folder.</summary>
    private string MoveRun1Away(Workspace ws)
    {
        var moved = repo.WorktreePath("moved");
        repo.Git("worktree", "unlock", ws.Path);
        repo.Git("worktree", "move", ws.Path, moved);
        Assert.False(Directory.Exists(ws.Path));
        return moved;
    }

    [Fact]
    public async Task Remove_by_branch_leaves_a_worktree_that_was_moved_elsewhere_alone()
    {
        var ws = await CreateRun1Async();
        var moved = MoveRun1Away(ws);

        await provider.RemoveAsync(repo.Path, ws.Path, Branch, CancellationToken.None);

        Assert.True(Directory.Exists(ws.GitDir), "the moved worktree's registration was deleted");
        Assert.True(File.Exists(Path.Combine(moved, "a.txt")));
        TempRepo.Run(moved, "status", "--porcelain");
    }

    [Fact]
    public async Task Remove_by_branch_refuses_a_foreign_folder_at_the_stored_path()
    {
        var ws = await CreateRun1Async();
        var moved = MoveRun1Away(ws);
        Directory.CreateDirectory(ws.Path);
        File.WriteAllText(Path.Combine(ws.Path, "keep.txt"), "mine");

        await ThrowsWorkspaceAsync(() => provider.RemoveAsync(repo.Path, ws.Path, Branch, CancellationToken.None));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(ws.Path, "keep.txt")));
        Assert.True(Directory.Exists(ws.GitDir), "the moved worktree's registration was deleted");
        TempRepo.Run(moved, "status", "--porcelain");
    }

    [Fact]
    public async Task Remove_matches_by_path_first_when_a_branch_is_given()
    {
        var ws = await CreateRun1Async();

        await provider.RemoveAsync(repo.Path, ws.Path, "cfactory/run-9", CancellationToken.None);

        Assert.False(Directory.Exists(ws.Path));
        Assert.False(Directory.Exists(ws.GitDir));
    }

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

    [Fact]
    public async Task Diff_is_empty_when_nothing_changed()
    {
        var ws = await CreateRun1Async();

        Assert.Equal("", await provider.DiffAsync(ws, CancellationToken.None));
    }

    [Fact]
    public async Task Snapshot_is_the_same_until_the_worktree_content_changes()
    {
        var ws = await CreateRun1Async();
        var file = Path.Combine(ws.Path, "a.txt");
        File.WriteAllText(file, "first attempt\n");
        var first = await provider.SnapshotAsync(ws, default);
        Assert.NotNull(first);
        Assert.Equal(first, await provider.SnapshotAsync(ws, default));

        // The same file is still the only changed one: only its content tells the two attempts apart.
        File.WriteAllText(file, "second attempt\n");
        var second = await provider.SnapshotAsync(ws, default);
        Assert.NotEqual(first, second);

        File.WriteAllText(Path.Combine(ws.Path, "new.txt"), "untracked\n");
        Assert.NotEqual(second, await provider.SnapshotAsync(ws, default));
    }

    [Fact]
    public async Task Repair_diff_compares_reviewed_trees_not_HEAD_and_includes_removals()
    {
        var ws = await CreateRun1Async();
        var file = Path.Combine(ws.Path, "a.txt");
        var transient = Path.Combine(ws.Path, "transient.txt");
        File.WriteAllText(file, "first attempt\n");
        File.WriteAllText(transient, "temporary\n");
        var first = await provider.ReviewDiffAsync(ws, null, default);
        Assert.Null(first.Repair);
        Assert.NotNull(first.Tree);
        Assert.Equal("", (await provider.ReviewDiffAsync(ws, first.Tree, default)).Repair);
        File.WriteAllText(file, "second attempt\n");
        File.Delete(transient);
        var second = await provider.ReviewDiffAsync(ws, first.Tree, default);
        Assert.Contains("-first attempt\n+second attempt", second.Repair);
        Assert.Contains("-temporary", second.Repair);
        Assert.DoesNotContain("transient.txt", second.Full);
        Assert.Contains("-a.txt\n+second attempt", second.Full);
    }

    [Fact]
    public async Task Diff_shows_a_modified_tracked_file()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "new\n");

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("diff --git a/a.txt b/a.txt", diff);
        Assert.Contains("\n-a.txt\n", diff);
        Assert.Contains("\n+new\n", diff);
        Assert.DoesNotContain("b.txt", diff);
    }

    [Fact]
    public async Task Diff_includes_an_untracked_file_in_full()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "fresh.txt"), "content\n");

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("diff --git a/fresh.txt b/fresh.txt", diff);
        Assert.Contains("new file mode", diff);
        Assert.Contains("+content", diff);
    }

    [Fact]
    public async Task Diff_shows_a_deleted_file()
    {
        var ws = await CreateRun1Async();
        File.Delete(Path.Combine(ws.Path, "b.txt"));

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("deleted file mode", diff);
        Assert.Contains("-b.txt", diff);
    }

    [Fact]
    public async Task Diff_shows_a_renamed_file_as_a_rename()
    {
        var ws = await CreateRun1Async();
        File.Move(Path.Combine(ws.Path, "a.txt"), Path.Combine(ws.Path, "renamed.txt"));

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("rename from a.txt", diff);
        Assert.Contains("rename to renamed.txt", diff);
    }

    [Fact]
    public async Task Diff_marks_a_binary_file_without_its_content()
    {
        var ws = await CreateRun1Async();
        File.WriteAllBytes(Path.Combine(ws.Path, "data.bin"), [0x41, 0x00, 0x42, 0x00, 0x43]);

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("Binary files", diff);
        Assert.Contains("data.bin", diff);
        Assert.DoesNotContain('\0', diff);
        Assert.DoesNotContain("ABC", diff);
    }

    [Fact]
    public async Task Diff_names_files_with_spaces_and_non_ascii_characters_unescaped()
    {
        var ws = await CreateRun1Async();
        Directory.CreateDirectory(Path.Combine(ws.Path, "Räk mapp"));
        File.WriteAllText(Path.Combine(ws.Path, "Räk mapp", "a b.txt"), "x\n");

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Contains("Räk mapp/a b.txt", diff);
        Assert.DoesNotContain("\\303", diff);
    }

    [Fact]
    public async Task Diff_leaves_the_index_and_the_later_commit_unaffected()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");
        File.WriteAllText(Path.Combine(ws.Path, "c.txt"), "new\n");
        File.Delete(Path.Combine(ws.Path, "b.txt"));
        var statusBefore = TempRepo.Run(ws.Path, "status", "--porcelain");
        var indexBefore = TempRepo.Run(ws.Path, "ls-files", "--stage");
        var gitDirBefore = Directory.EnumerateFileSystemEntries(ws.GitDir).Select(Path.GetFileName).Order().ToList();

        await provider.DiffAsync(ws, CancellationToken.None);

        Assert.Equal(statusBefore, TempRepo.Run(ws.Path, "status", "--porcelain"));
        Assert.Equal(indexBefore, TempRepo.Run(ws.Path, "ls-files", "--stage"));
        Assert.Equal(gitDirBefore, Directory.EnumerateFileSystemEntries(ws.GitDir).Select(Path.GetFileName).Order().ToList());

        await provider.CommitAllAsync(ws, "change", CancellationToken.None);
        Assert.Equal("a.txt\nb.txt\nc.txt", repo.Git("diff", "--name-only", "main", Branch));
    }

    [Fact]
    public async Task Diff_runs_no_external_diff_program()
    {
        var marker = Path.Combine(repo.Root, "external-ran.txt");
        repo.Git("config", "diff.external", $"sh -c 'echo external >> \"{marker.Replace('\\', '/')}\"' --");
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        // Negative control: a plain git diff runs the program.
        TempRepo.TryRun(ws.Path, "diff");
        Assert.True(File.Exists(marker), "plain git diff did not run the external program, so this test would prove nothing");
        File.Delete(marker);

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.False(File.Exists(marker), "the external diff program ran");
        Assert.Contains("+changed", diff);
    }

    [Fact]
    public async Task Diff_runs_no_textconv_program()
    {
        var marker = Path.Combine(repo.Root, "textconv-ran.txt");
        repo.WriteFile(".gitattributes", "*.txt diff=mark\n");
        repo.Git("add", "-A");
        repo.Git("commit", "--quiet", "-m", "attributes");
        repo.Git("config", "diff.mark.textconv", $"sh -c 'echo textconv >> \"{marker.Replace('\\', '/')}\"; cat \"$0\"'");
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, "a.txt"), "changed\n");

        // Negative control: a plain git diff runs the program.
        TempRepo.TryRun(ws.Path, "diff");
        Assert.True(File.Exists(marker), "plain git diff did not run the textconv program, so this test would prove nothing");
        File.Delete(marker);

        var diff = await provider.DiffAsync(ws, CancellationToken.None);

        Assert.False(File.Exists(marker), "the textconv program ran");
        Assert.Contains("+changed", diff);
    }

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

    /// <summary>HEAD, refs, index entries, status and worktrees of a repository, to show that nothing touched it.</summary>
    private static string RepoState(TempRepo r) => string.Join("|",
        r.Git("rev-parse", "HEAD"),
        r.Git("show-ref"),
        r.Git("ls-files", "--stage"),
        r.Git("diff", "--cached", "--name-only"),
        r.Git("status", "--porcelain"),
        r.Git("worktree", "list", "--porcelain"));

    private static void DeleteGitFile(Workspace ws)
    {
        var gitFile = Path.Combine(ws.Path, ".git");
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.Delete(gitFile);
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
