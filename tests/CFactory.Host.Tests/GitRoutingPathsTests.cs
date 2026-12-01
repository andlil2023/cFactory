using CFactory.Core;
using CFactory.Workspaces;
using CFactory.Workspaces.Tests;

namespace CFactory.Host.Tests;

public sealed class GitRoutingPathsTests
{
    private static readonly CancellationToken NoCancel = CancellationToken.None;
    private readonly GitWorkspaceProvider provider = new();

    [Fact]
    public async Task Routing_reports_net_worktree_paths_not_status_or_staged_contents()
    {
        using var repo = new TempRepo("Committed.cs", "Reverted.xaml", "Staged.cs", "Dirty.cs");
        repo.WriteFile(".gitignore", "*.ignored\n");
        repo.Git("add", ".gitignore");
        repo.Git("commit", "-m", "ignore fixtures");
        var ws = await CreateAsync(repo);

        Write(ws, "Committed.cs", "committed change\n");
        Write(ws, "Reverted.xaml", "intermediate change\n");
        await provider.CommitAllAsync(ws, "change", NoCancel);
        Write(ws, "Reverted.xaml", "Reverted.xaml\n");
        await provider.CommitAllAsync(ws, "revert XAML", NoCancel);

        Assert.Empty(await provider.ChangedFilesAsync(ws, NoCancel));
        Assert.Equal(["Committed.cs"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));

        Write(ws, "Staged.cs", "staged change no longer on disk\n");
        TempRepo.Run(ws.Path, "add", "Staged.cs");
        Write(ws, "Staged.cs", "Staged.cs\n");
        Write(ws, "Dirty.cs", "unstaged change\n");
        Write(ws, "Views/New [dialog] å.xaml", "untracked\n");
        Write(ws, "local.ignored", "ignored and untracked\n");
        Write(ws, "forced.ignored", "force-added despite the ignore rule\n");
        TempRepo.Run(ws.Path, "add", "-f", "forced.ignored");
        var index = ReadIndex(ws);

        Assert.Equal(["Committed.cs", "Dirty.cs", "Views/New [dialog] å.xaml", "forced.ignored"],
            await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_includes_edits_hidden_by_either_index_flag_without_changing_the_index()
    {
        using var repo = new TempRepo("View.xaml", "README.md", "Helper.cs", "Both.css");
        var ws = await CreateAsync(repo);
        TempRepo.Run(ws.Path, "update-index", "--assume-unchanged", "Helper.cs", "Both.css");
        TempRepo.Run(ws.Path, "update-index", "--skip-worktree", "View.xaml", "Both.css");
        var index = ReadIndex(ws);
        Write(ws, "View.xaml", "edited but skip-worktree\n");
        Write(ws, "Helper.cs", "edited but assume-unchanged\n");
        Write(ws, "Both.css", "edited with both flags\n");
        Write(ws, "README.md", "ordinary edit\n");

        Assert.Equal(["Both.css", "Helper.cs", "README.md", "View.xaml"],
            await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
    }

    [Fact]
    public async Task Routing_reads_same_size_edits_even_when_index_stat_data_matches()
    {
        using var repo = new TempRepo("View.xaml", "README.md");
        repo.Git("config", "core.trustctime", "false");
        repo.Git("config", "core.checkStat", "minimal");
        var ws = await CreateAsync(repo);
        var view = Path.Combine(ws.Path, "View.xaml");
        // Populate the index with a non-racy mtime, then change contents without changing size or mtime.
        File.SetLastWriteTimeUtc(view, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        TempRepo.Run(ws.Path, "update-index", "--refresh");
        var originalTime = File.GetLastWriteTimeUtc(view);
        var originalSize = new FileInfo(view).Length;
        Write(ws, "View.xaml", "view.xaml\n");
        File.SetLastWriteTimeUtc(view, originalTime);
        Assert.Equal(originalSize, new FileInfo(view).Length);
        Assert.Equal(originalTime, File.GetLastWriteTimeUtc(view));
        Write(ws, "README.md", "ordinary edit\n");
        Assert.Equal(["README.md"], await provider.ChangedFilesAsync(ws, NoCancel));
        var index = ReadIndex(ws);

        Assert.Equal(["README.md", "View.xaml"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_preserves_leading_bom_character_in_first_changed_name()
    {
        using var repo = new TempRepo();
        var ws = await CreateAsync(repo);
        const string bomPath = "\uFEFFView.xaml";
        const string replacementCharacterPath = "\uFFFDHelper.cs";
        Write(ws, bomPath, "new view\n");
        Write(ws, replacementCharacterPath, "new helper\n");
        var index = ReadIndex(ws);

        Assert.Equal([bomPath, replacementCharacterPath], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_distinguishes_empty_input_from_failed_git_or_index_reads()
    {
        using var repo = new TempRepo();
        var ws = await CreateAsync(repo);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(await provider.ChangedFilesFromBaseAsync(ws, NoCancel)));

        var missingBase = ws with { BaseCommit = "0000000000000000000000000000000000000001" };
        Assert.Null(await provider.ChangedFilesFromBaseAsync(missingBase, NoCancel));
        await Assert.ThrowsAsync<WorkspaceException>(() => provider.DiffFromBaseAsync(missingBase, NoCancel));

        byte[] corrupt = [1, 2, 3];
        File.WriteAllBytes(Path.Combine(ws.GitDir, "index"), corrupt);
        Assert.Null(await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(corrupt, ReadIndex(ws));
        var indexPath = Path.Combine(ws.GitDir, "index");
        File.Delete(indexPath);
        Assert.Null(await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.False(File.Exists(indexPath));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_does_not_mistake_sparse_checkout_omissions_for_deletions()
    {
        using var repo = new TempRepo("README.md");
        var ws = await CreateAsync(repo);
        Write(ws, "Views/View.xaml", "committed UI change\n");
        await provider.CommitAllAsync(ws, "add a view", NoCancel);
        TempRepo.Run(ws.Path, "sparse-checkout", "set", "--no-cone", "/README.md");
        Assert.False(File.Exists(Path.Combine(ws.Path, "Views", "View.xaml")));
        Write(ws, "README.md", "ordinary edit\n");

        Assert.Null(await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Theory]
    [InlineData("nested")]
    [InlineData("View.xaml")]
    public async Task Routing_does_not_treat_failed_verification_as_unavailable(string nestedPath)
    {
        using var repo = RepoWithGitlink();
        var ws = await CreateAsync(repo);
        Directory.CreateDirectory(Path.Combine(ws.Path, nestedPath, ".git"));
        var ex = await Assert.ThrowsAsync<WorkspaceException>(() => provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Contains("workspace tampered", ex.Message);
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_reports_a_committed_gitlink_pointer_change_alongside_a_dirty_readme()
    {
        using var repo = RepoWithGitlink();
        var ws = await CreateAsync(repo);
        var index = ReadIndex(ws);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(await provider.ChangedFilesFromBaseAsync(ws, NoCancel)));
        Assert.Equal(index, ReadIndex(ws));

        TempRepo.Run(ws.Path, "update-index", "--cacheinfo", $"160000,{ws.BaseCommit},View.xaml");
        TempRepo.Run(ws.Path, "-c", "diff.ignoreSubmodules=none", "commit", "-m", "update gitlink pointer");
        Write(ws, "README.md", "ordinary edit\n");
        index = ReadIndex(ws);

        Assert.Equal(["README.md", "View.xaml"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
        Assert.Equal(["README.md"], await provider.ChangedFilesAsync(ws, NoCancel));
        var ordinaryDiff = await provider.DiffFromBaseAsync(ws, NoCancel);
        Assert.Contains("README.md", ordinaryDiff);
        Assert.DoesNotContain("View.xaml", ordinaryDiff);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Routing_reports_regular_file_replacing_gitlink_even_if_not_staged(bool staged)
    {
        using var repo = RepoWithGitlink();
        var ws = await CreateAsync(repo);
        var view = Path.Combine(ws.Path, "View.xaml");
        if (Directory.Exists(view)) Directory.Delete(view);
        Write(ws, "View.xaml", "regular file replacing gitlink\n");
        if (staged) TempRepo.Run(ws.Path, "add", "-f", "--", "View.xaml");
        Write(ws, "README.md", "ordinary edit\n");
        var index = ReadIndex(ws);

        Assert.Equal(["README.md", "View.xaml"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Theory]
    [InlineData("scratch/View.xaml")]
    [InlineData("scratch/nested/View.xaml")]
    public async Task Routing_does_not_restore_gitlink_blocked_by_ignored_ancestor_file(string gitlinkPath)
    {
        using var repo = RepoWithGitlink(gitlinkPath, "/scratch\n");
        var ws = await CreateAsync(repo);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(await provider.ChangedFilesFromBaseAsync(ws, NoCancel)));

        var scratch = Path.Combine(ws.Path, "scratch");
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
        Write(ws, "scratch", "ignored regular file blocking the gitlink path\n");
        Write(ws, "README.md", "ordinary edit\n");
        var index = ReadIndex(ws);

        Assert.Equal(["README.md", gitlinkPath], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_reports_directory_contents_replacing_gitlink()
    {
        using var repo = RepoWithGitlink();
        var ws = await CreateAsync(repo);
        Write(ws, "View.xaml/New.cs", "untracked replacement content\n");
        var index = ReadIndex(ws);

        Assert.Equal(["View.xaml", "View.xaml/New.cs"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_does_not_restore_a_staged_gitlink_deletion()
    {
        using var repo = RepoWithGitlink();
        var ws = await CreateAsync(repo);
        TempRepo.Run(ws.Path, "update-index", "--force-remove", "--", "View.xaml");
        Write(ws, "README.md", "ordinary edit\n");
        var index = ReadIndex(ws);

        Assert.Equal(["README.md", "View.xaml"], await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Routing_returns_unavailable_rather_than_partial_names_for_an_unresolved_gitlink()
    {
        using var repo = new TempRepo("README.md");
        var ws = await CreateAsync(repo);
        // A staged gitlink that did not come from HEAD, with no checkout from which to infer its current state.
        TempRepo.Run(ws.Path, "update-index", "--add", "--cacheinfo", $"160000,{ws.BaseCommit},sub");
        Write(ws, "README.md", "ordinary edit\n");
        var index = ReadIndex(ws);

        Assert.Null(await provider.ChangedFilesFromBaseAsync(ws, NoCancel));
        Assert.Equal(index, ReadIndex(ws));
        Assert.Empty(RoutingArtifacts(ws));
    }

    [Fact]
    public async Task Cancelling_during_routing_staging_removes_the_temporary_index_and_lock()
    {
        using var repo = new TempRepo("View.xaml");
        var ws = await CreateAsync(repo);
        Write(ws, ".gitattributes", "View.xaml filter=routing-test\n");
        Write(ws, "View.xaml", "edited to trigger the filter when git add runs\n");
        // Git's own sh works on Git for Windows too. The marker is written only once add is inside the filter.
        repo.Git("config", "filter.routing-test.clean", "sh -c 'echo staging > routing-staging.started; sleep 60; cat'");
        var started = Path.Combine(ws.Path, "routing-staging.started");
        var index = ReadIndex(ws);
        using var cts = new CancellationTokenSource();
        var read = provider.ChangedFilesFromBaseAsync(ws, cts.Token);
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            while (!File.Exists(started) && !read.IsCompleted && DateTime.UtcNow < deadline)
                await Task.Delay(50);

            Assert.True(File.Exists(started), "Git never entered the staging filter: " + read.Exception?.GetBaseException().Message);
            Assert.False(read.IsCompleted);
            Assert.Contains(RoutingArtifacts(ws), file => file.EndsWith(".lock", StringComparison.Ordinal));
        }
        finally
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        Assert.Empty(RoutingArtifacts(ws));
        Assert.Equal(index, ReadIndex(ws));
    }

    private static TempRepo RepoWithGitlink(string path = "View.xaml", string? ignoreRule = null)
    {
        var repo = new TempRepo("README.md");
        try
        {
            if (ignoreRule is not null)
            {
                repo.WriteFile(".gitignore", ignoreRule);
                repo.Git("add", ".gitignore");
            }
            var target = repo.Git("rev-parse", "HEAD");
            // A gitlink needs a recorded object ID, but no submodule checkout or .gitmodules file for these tests.
            repo.Git("update-index", "--add", "--cacheinfo", $"160000,{target},{path}");
            repo.Git("-c", "diff.ignoreSubmodules=none", "commit", "-m", "record gitlink");
            return repo;
        }
        catch
        {
            repo.Dispose();
            throw;
        }
    }

    private Task<Workspace> CreateAsync(TempRepo repo) =>
        provider.CreateAsync(repo.Path, "main", repo.WorktreePath("routing"), "cfactory/routing", NoCancel);

    private static byte[] ReadIndex(Workspace ws) => File.ReadAllBytes(Path.Combine(ws.GitDir, "index"));

    private static IEnumerable<string> RoutingArtifacts(Workspace ws) =>
        Directory.EnumerateFiles(ws.GitDir, "cfactory-routing-index-*");

    private static void Write(Workspace ws, string path, string contents)
    {
        var file = Path.Combine(ws.Path, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, contents);
    }
}
