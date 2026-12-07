using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

public sealed partial class GitWorkspaceRemovalTests : GitWorkspaceTestBase
{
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

}

public sealed partial class GitWorkspaceRemovalTests
{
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

}

