using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed class GitWorkspaceDiffTests : GitWorkspaceTestBase
{
    [Fact]
    public async Task Blocked_snapshot_tracks_force_added_ignored_file_and_survives_pruned_baseline()
    {
        var ws = await CreateRun1Async();
        File.WriteAllText(Path.Combine(ws.Path, ".gitignore"), "ignored.txt\n");
        var file = Path.Combine(ws.Path, "ignored.txt");
        File.WriteAllText(file, "first\n");
        repo.Git("-C", ws.Path, "add", "-f", "ignored.txt");
        var index = repo.Git("-C", ws.Path, "ls-files", "--stage");
        var first = await provider.BlockedCandidateDiffAsync(ws, null, default);
        File.WriteAllText(file, "second\n");
        var second = await provider.BlockedCandidateDiffAsync(ws, first.Tree, default);
        Assert.Contains("-first\n+second", second.Repair);
        Assert.Equal(index, repo.Git("-C", ws.Path, "ls-files", "--stage"));
        repo.Git("prune", "--expire=now");
        var afterPrune = await provider.BlockedCandidateDiffAsync(ws, first.Tree, default);
        Assert.NotNull(afterPrune.Tree);
        Assert.Null(afterPrune.Repair);
    }

    [Fact]
    public async Task Blocked_repair_delta_includes_staged_gitlink_when_config_hides_submodules()
    {
        var ws = await CreateRun1Async();
        var firstPointer = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        TempRepo.Run(ws.Path, "update-index", "--add", "--cacheinfo", $"160000,{firstPointer},module");
        TempRepo.Run(ws.Path, "commit", "-m", "gitlink");
        Directory.CreateDirectory(Path.Combine(ws.Path, "module"));
        var secondPointer = TempRepo.Run(ws.Path, "rev-parse", "HEAD").Trim();
        repo.Git("config", "diff.ignoreSubmodules", "all");
        var first = await provider.BlockedCandidateDiffAsync(ws, null, default);
        TempRepo.Run(ws.Path, "update-index", "--cacheinfo", $"160000,{secondPointer},module");
        var index = TempRepo.Run(ws.Path, "ls-files", "--stage");
        var second = await provider.BlockedCandidateDiffAsync(ws, first.Tree, default);
        Assert.Contains("-Subproject commit " + firstPointer, second.Repair);
        Assert.Contains("+Subproject commit " + secondPointer, second.Repair);
        Assert.Equal(index, TempRepo.Run(ws.Path, "ls-files", "--stage"));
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

}

