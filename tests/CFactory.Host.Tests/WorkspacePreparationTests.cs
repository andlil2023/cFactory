using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;
using CFactory.Workspaces.Tests;

namespace CFactory.Host.Tests;

public sealed class WorkspacePreparationTests
{
    private const string BaseBranch = "release/develop";
    private const string LocalRef = "refs/heads/" + BaseBranch;
    private const string ExpandedRef = "refs/heads/" + LocalRef;
    private const string CachedRef = "refs/remotes/origin/" + BaseBranch;
    private const string FetchRefs = "refs/cfactory/fetch/";
    private const string Secret = "secret-remote-location-sentinel";

    [Fact]
    public async Task Each_new_run_uses_the_fetched_tip_without_changing_the_dirty_target()
    {
        using var repo = new TempRepo("tracked.txt");
        var (origin, writer, target) = CloneFromBareOrigin(repo);
        var stale = TempRepo.Run(target, "rev-parse", LocalRef);
        // Keep a similarly named remote head at the old tip; only the configured head should advance.
        TempRepo.Run(origin, "update-ref", ExpandedRef, stale);
        // Even a configured fetch mapping into the local heads must not be used by preparation.
        const string mappedRef = "refs/heads/should-not-be-created";
        TempRepo.Run(target, "config", "--add", "remote.origin.fetch", $"+{LocalRef}:{mappedRef}");
        var hooks = Path.Combine(repo.Root, "operator-hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "post-checkout");
        File.WriteAllText(hook, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        TempRepo.Run(target, "config", "core.hooksPath", hooks);

        var tracked = Path.Combine(target, "tracked.txt");
        var untracked = Path.Combine(target, "untracked.txt");
        var index = Path.Combine(target, ".git", "index");
        File.WriteAllText(tracked, "staged\n");
        TempRepo.Run(target, "add", "tracked.txt");
        File.WriteAllText(tracked, "unstaged\n");
        File.WriteAllText(untracked, "untracked\n");
        var indexBefore = File.ReadAllBytes(index);
        var trackedBefore = File.ReadAllBytes(tracked);
        var untrackedBefore = File.ReadAllBytes(untracked);

        var store = new InMemoryRunStore();
        var step = CreateStep(repo, target, store);
        var previousTip = stale;
        foreach (var content in new[] { "first advance\n", "second advance\n" })
        {
            // Push the object via an unambiguous ref, then advance the exact head by name.
            // A push directly to LocalRef sees both LocalRef and ExpandedRef as matches.
            var tip = PushAdvance(writer, "refs/heads/test-published", content);
            TempRepo.Run(origin, "update-ref", LocalRef, tip, previousTip);
            Assert.NotEqual(previousTip, tip);
            previousTip = tip;
            Assert.Equal(stale, TempRepo.Run(target, "rev-parse", LocalRef));
            Assert.Equal(stale, TempRepo.Run(target, "rev-parse", CachedRef));

            var context = await NewContextAsync(store, target);
            var result = await step.ExecuteAsync(context, IgnoreOutput, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            var workspace = Assert.IsType<Workspace>(context.Workspace);
            Assert.Equal(tip, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
            Assert.Equal(tip, workspace.BaseCommit);
            Assert.Equal($"refs/heads/cfactory/run-{context.Run.Id}", TempRepo.Run(workspace.Path, "symbolic-ref", "HEAD"));
            Assert.Equal(LocalRef, TempRepo.Run(target, "symbolic-ref", "HEAD"));
            Assert.Equal(stale, TempRepo.Run(target, "rev-parse", LocalRef));
            Assert.Equal(stale, TempRepo.Run(target, "rev-parse", CachedRef));
            Assert.Equal(indexBefore, File.ReadAllBytes(index));
            Assert.Equal(trackedBefore, File.ReadAllBytes(tracked));
            Assert.Equal(untrackedBefore, File.ReadAllBytes(untracked));
            Assert.Empty(TempRepo.Run(target, "for-each-ref", FetchRefs, mappedRef));
        }
        var registrations = TempRepo.Run(target, "worktree", "list", "--porcelain");
        Assert.Equal(2, registrations.Split('\n').Count(line => line.TrimEnd('\r') == "locked cfactory run"));
    }

    [Theory]
    [InlineData("missing origin")]
    [InlineData("deleted branch")]
    [InlineData("unavailable origin")]
    public async Task Preparation_fails_closed_even_when_both_stale_refs_resolve(string failure)
    {
        using var repo = new TempRepo("tracked.txt");
        var (origin, writer, target) = CloneFromBareOrigin(repo);
        var stale = TempRepo.Run(target, "rev-parse", LocalRef);
        switch (failure)
        {
            case "missing origin":
                // Leave a repository Git could otherwise use as a relative fetch URL named 'origin'.
                TempRepo.Run(target, "clone", "--quiet", "--bare", writer, "origin");
                // Unlike `remote remove`, removing the config preserves the stale tracking ref.
                TempRepo.Run(target, "config", "--remove-section", "remote.origin");
                break;
            case "deleted branch":
                // Delete the real head before installing the decoy, so the deletion push is unambiguous.
                var decoy = PushAdvance(writer, LocalRef, "decoy tip\n");
                Assert.NotEqual(stale, decoy);
                TempRepo.Run(writer, "push", "--quiet", "origin", ":" + LocalRef);
                TempRepo.Run(origin, "update-ref", ExpandedRef, decoy);
                Assert.Empty(TempRepo.Run(origin, "for-each-ref", "--format=%(refname)", LocalRef));
                Assert.Equal(decoy, TempRepo.Run(origin, "show-ref", "--verify", "--hash", ExpandedRef));
                break;
            case "unavailable origin":
                TempRepo.Run(target, "remote", "set-url", "origin", Path.Combine(repo.Root, Secret));
                break;
        }
        Assert.Equal(stale, TempRepo.Run(target, "rev-parse", LocalRef));
        Assert.Equal(stale, TempRepo.Run(target, "rev-parse", CachedRef));
        var registrations = TempRepo.Run(target, "worktree", "list", "--porcelain");
        var store = new InMemoryRunStore();
        var context = await NewContextAsync(store, target);

        var result = await CreateStep(repo, target, store).ExecuteAsync(context, IgnoreOutput, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("origin", result.Error);
        Assert.Contains(BaseBranch, result.Error);
        Assert.Contains(failure == "missing origin" ? "configure" : "Check", result.Error);
        Assert.DoesNotContain(Secret, result.Error);
        Assert.Null(context.Workspace);
        var run = await store.GetRunAsync(context.Run.Id);
        Assert.Null(run!.Branch);
        Assert.Null(run.WorktreePath);
        Assert.Empty(TempRepo.Run(target, "for-each-ref", "refs/heads/cfactory/", FetchRefs));
        Assert.Equal(registrations, TempRepo.Run(target, "worktree", "list", "--porcelain"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(repo.WorktreeRoot));
    }

    [Fact]
    public async Task An_explicit_abbreviated_pin_creates_and_reopens_locally_without_origin()
    {
        using var repo = new TempRepo("tracked.txt");
        repo.Git("branch", BaseBranch);
        var pinned = repo.Git("rev-parse", "HEAD");
        repo.Git("switch", BaseBranch);
        repo.Git("commit", "--quiet", "--allow-empty", "-m", "newer local tip");
        var store = new InMemoryRunStore();
        var run = store.AddBenchRun("bench:local#1", "prepare", PbiSnapshot.Create("PBI"), "r", repo.Path, pinned[..12], 0);
        var context = new RunContext(run, repo.Path);
        var step = CreateStep(repo, repo.Path, store);

        var created = await step.ExecuteAsync(context, IgnoreOutput, CancellationToken.None);

        Assert.True(created.Success, created.Error);
        var workspace = Assert.IsType<Workspace>(context.Workspace);
        Assert.Equal(pinned, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
        Assert.Equal(pinned, workspace.BaseCommit);

        var reopened = new RunContext((await store.GetRunAsync(run.Id))!, repo.Path);
        var opened = await step.ExecuteAsync(reopened, IgnoreOutput, CancellationToken.None);

        Assert.True(opened.Success, opened.Error);
        Assert.Equal(workspace, reopened.Workspace);
    }

    private static (string Origin, string Writer, string Target) CloneFromBareOrigin(TempRepo repo)
    {
        var origin = Path.Combine(repo.Root, "origin.git");
        var writer = Path.Combine(repo.Root, "writer");
        var target = Path.Combine(repo.Root, "target");
        repo.Git("branch", BaseBranch);
        repo.Git("clone", "--quiet", "--bare", repo.Path, origin);
        foreach (var clone in new[] { writer, target })
            TempRepo.Run(repo.Root, "clone", "--quiet", "--no-local", "-c", "core.autocrlf=false", "--branch", BaseBranch, origin, clone);
        return (origin, writer, target);
    }

    private static string PushAdvance(string writer, string destination, string content)
    {
        File.WriteAllText(Path.Combine(writer, "tracked.txt"), content);
        TempRepo.Run(writer, "add", "tracked.txt");
        TempRepo.Run(writer, "-c", "user.name=" + TempRepo.UserName, "-c", "user.email=" + TempRepo.UserEmail,
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", "advance remote branch");
        TempRepo.Run(writer, "push", "--quiet", "origin", $"HEAD:{destination}");
        return TempRepo.Run(writer, "rev-parse", "HEAD");
    }

    private static PrepareWorkspaceStep CreateStep(TempRepo repo, string target, InMemoryRunStore store) =>
        new(store, new GitWorkspaceProvider(), new FactoryConfig
        {
            Repos = new() { ["r"] = new RepoConfig { Path = target, BaseBranch = BaseBranch } },
        }, repo.WorktreeRoot);

    private static async Task<RunContext> NewContextAsync(InMemoryRunStore store, string target) =>
        new(await store.AddRunAsync("text", "prepare", PbiSnapshot.Create("PBI"), "r", target), target);

    private static Task IgnoreOutput(string stream, string line) => Task.CompletedTask;
}
