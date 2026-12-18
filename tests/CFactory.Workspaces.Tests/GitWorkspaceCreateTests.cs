using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class GitWorkspaceCreateTests : GitWorkspaceTestBase
{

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
    public async Task Delivery_history_does_not_accept_local_replacements_or_revision_expressions()
    {
        var ws = await CreateRun1Async();
        var other = repo.Git("commit-tree", "HEAD^{tree}", "-m", "unrelated root");
        repo.Git("replace", "--graft", ws.BaseCommit, other);
        Assert.Equal(0, TempRepo.TryRun(repo.Path, "merge-base", "--is-ancestor", other, ws.BaseCommit).ExitCode);
        Assert.False(await provider.IncludesMergeAsync(ws, other, CancellationToken.None));
        Assert.False(await provider.IncludesMergeAsync(ws, "HEAD", CancellationToken.None));
        Assert.True(await provider.IncludesMergeAsync(ws, ws.BaseCommit, CancellationToken.None));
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
        Assert.Equal(["a.txt", "renamed.txt"], (await provider.TestImpactChangesAsync(ws, default)).Order());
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

}

