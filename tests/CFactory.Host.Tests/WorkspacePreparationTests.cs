using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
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
    public async Task Local_only_uses_committed_local_branch_without_origin_and_records_the_exact_base()
    {
        using var repo = new TempRepo("tracked.txt");
        repo.Git("branch", BaseBranch);
        var tip = TempRepo.Run(repo.Path, "rev-parse", LocalRef);
        var file = Path.Combine(repo.Path, "tracked.txt");
        File.WriteAllText(file, "dirty checkout");
        var store = new InMemoryRunStore();
        var config = new FactoryConfig
        {
            Repos = new() { ["r"] = new RepoConfig { Path = repo.Path, BaseBranch = BaseBranch, LocalOnly = true } }
        };
        var step = new PrepareWorkspaceStep(store, new GitWorkspaceProvider(), config, repo.WorktreeRoot);
        var context = await NewContextAsync(store, repo.Path);
        var result = await step.ExecuteAsync(context, IgnoreOutput, default);
        Assert.True(result.Success, result.Error);
        Assert.Equal(tip, (await store.GetRunAsync(context.Run.Id))!.BaseCommit);
        Assert.Equal(tip, TempRepo.Run(context.Workspace!.Path, "rev-parse", "HEAD"));
        Assert.NotEqual("dirty checkout", File.ReadAllText(Path.Combine(context.Workspace.Path, "tracked.txt")));
        Assert.Equal("dirty checkout", File.ReadAllText(file));

        // A tag of the same name must not satisfy a missing branch.
        repo.Git("branch", "-D", BaseBranch);
        repo.Git("tag", BaseBranch);
        var missing = await step.ExecuteAsync(await NewContextAsync(store, repo.Path), IgnoreOutput, default);
        Assert.False(missing.Success);
        Assert.Contains("Local branch", missing.Error);
    }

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

        var database = Path.Combine(repo.Root, "runs.db");
        var created = new List<(long Id, Workspace Workspace)>();
        var previousTip = stale;
        const string retained = "keep this uncommitted work\n";
        string? firstRunHead = null;
        await using (var store = new SqliteRunStore(database, TimeProvider.System))
        {
            await store.InitializeAsync();
            var step = CreateStep(repo, target, store);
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
                var output = new List<string>();
                var result = await step.ExecuteAsync(context, (stream, line) =>
                {
                    Assert.Equal("system", stream);
                    output.Add(line);
                    return Task.CompletedTask;
                }, CancellationToken.None);

                Assert.True(result.Success, result.Error);
                var workspace = Assert.IsType<Workspace>(context.Workspace);
                Assert.Equal(tip, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
                Assert.Equal(tip, workspace.BaseCommit);
                Assert.Equal($"Worktree {workspace.Path} on branch {workspace.Branch} from origin/{BaseBranch} at {tip}", Assert.Single(output));
                Assert.Equal($"refs/heads/cfactory/run-{context.Run.Id}", TempRepo.Run(workspace.Path, "symbolic-ref", "HEAD"));
                Assert.Equal(LocalRef, TempRepo.Run(target, "symbolic-ref", "HEAD"));
                Assert.Equal(stale, TempRepo.Run(target, "rev-parse", LocalRef));
                Assert.Equal(stale, TempRepo.Run(target, "rev-parse", CachedRef));
                Assert.Equal(indexBefore, File.ReadAllBytes(index));
                Assert.Equal(trackedBefore, File.ReadAllBytes(tracked));
                Assert.Equal(untrackedBefore, File.ReadAllBytes(untracked));
                Assert.Empty(TempRepo.Run(target, "for-each-ref", FetchRefs, mappedRef));

                if (created.Count == 0)
                {
                    // Simulate a rewrite of the run branch only, so its merge base differs from its creation base.
                    TempRepo.Run(workspace.Path, "reset", "--hard", stale);
                    File.WriteAllText(Path.Combine(workspace.Path, "implemented.txt"), "implementation\n");
                    TempRepo.Run(workspace.Path, "add", "implemented.txt");
                    firstRunHead = Commit(workspace.Path, "implementation");
                    await store.SetRunCommitAsync(context.Run.Id, firstRunHead, ["implemented.txt"]);
                    File.WriteAllText(Path.Combine(workspace.Path, "retained.txt"), retained);
                }
                created.Add((context.Run.Id, workspace));
            }
        }
        var registrations = TempRepo.Run(target, "worktree", "list", "--porcelain");
        Assert.Equal(2, registrations.Split('\n').Count(line => line.TrimEnd('\r') == "locked cfactory run"));

        TempRepo.Run(target, "remote", "set-url", "origin", Path.Combine(repo.Root, "offline"));
        await using var reloaded = new SqliteRunStore(database, TimeProvider.System);
        await reloaded.InitializeAsync();
        foreach (var (id, workspace) in created)
        {
            var stored = Assert.IsType<Run>(await reloaded.GetRunAsync(id));
            Assert.Equal(workspace.BaseCommit, stored.BaseCommit);
            Assert.Equal(workspace.Branch, stored.Branch);
            Assert.Equal(workspace.Path, stored.WorktreePath);
        }

        var first = Assert.IsType<Run>(await reloaded.GetRunAsync(created[0].Id));
        Assert.Equal(firstRunHead, first.CommitSha);
        Assert.NotEqual(first.CommitSha, first.BaseCommit);
        var firstPath = created[0].Workspace.Path;
        Assert.Equal(stale, TempRepo.Run(firstPath, "merge-base", created[0].Workspace.BaseCommit, "refs/heads/" + first.Branch));
        var reopened = new RunContext(first, target);
        var reopenStep = CreateStep(repo, target, reloaded);
        var opened = await reopenStep.ExecuteAsync(reopened, IgnoreOutput, CancellationToken.None);
        Assert.True(opened.Success, opened.Error);
        Assert.Equal(created[0].Workspace, reopened.Workspace);
        Assert.Equal(firstRunHead, TempRepo.Run(firstPath, "rev-parse", "HEAD"));
        Assert.Equal("implementation\n", File.ReadAllText(Path.Combine(firstPath, "implemented.txt")));
        Assert.Equal(retained, File.ReadAllText(Path.Combine(firstPath, "retained.txt")));
        Assert.Equal(first.BaseCommit, (await reloaded.GetRunAsync(first.Id))!.BaseCommit);

        var unregistered = new RunContext(first with { WorktreePath = repo.WorktreePath("unregistered") }, target);
        var missing = await reopenStep.ExecuteAsync(unregistered, IgnoreOutput, CancellationToken.None);
        Assert.False(missing.Success);
        Assert.Contains("is not a worktree", missing.Error);
        Assert.Null(unregistered.Workspace);

        var gitFile = Path.Combine(firstPath, ".git");
        // Git for Windows hides the worktree's .git file, which prevents WriteAllText from overwriting it.
        File.SetAttributes(gitFile, FileAttributes.Normal);
        File.WriteAllText(gitFile, "gitdir: invalid\n");
        var tampered = new RunContext(first, target);
        var refused = await reopenStep.ExecuteAsync(tampered, IgnoreOutput, CancellationToken.None);
        Assert.False(refused.Success);
        Assert.Contains("workspace tampered", refused.Error);
        Assert.Null(tampered.Workspace);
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
        await using var store = new SqliteRunStore(Path.Combine(repo.Root, "runs.db"), TimeProvider.System);
        await store.InitializeAsync();
        var abbreviated = pinned[..12];
        var bench = await store.CreateBenchAsync(null, 1, "{}",
            [new BenchRunSpec("local", 1, "prepare", PbiSnapshot.Create("PBI"), "r", repo.Path, abbreviated)]);
        var item = Assert.Single(await store.ListBenchItemsAsync(bench.Id));
        var run = Assert.IsType<Run>(await store.GetRunAsync(item.RunId));
        var context = new RunContext(run, repo.Path);
        var step = CreateStep(repo, repo.Path, store);

        var created = await step.ExecuteAsync(context, IgnoreOutput, CancellationToken.None);

        Assert.True(created.Success, created.Error);
        var workspace = Assert.IsType<Workspace>(context.Workspace);
        Assert.Equal(pinned, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
        Assert.Equal(pinned, workspace.BaseCommit);

        var saved = Assert.IsType<Run>(await store.GetRunAsync(run.Id));
        Assert.Equal(abbreviated, saved.BaseCommit);
        var reopened = new RunContext(saved, repo.Path);
        var opened = await CreateStep(repo, repo.Path, store).ExecuteAsync(reopened, IgnoreOutput, CancellationToken.None);

        Assert.True(opened.Success, opened.Error);
        Assert.Equal(workspace, reopened.Workspace);
        Assert.Equal(pinned, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
        Assert.Equal(abbreviated, (await store.GetRunAsync(run.Id))!.BaseCommit);
    }

    [Fact]
    public async Task Legacy_workspace_reopens_with_its_local_merge_base_without_backfilling_provenance()
    {
        using var repo = new TempRepo("tracked.txt");
        repo.Git("switch", "-c", BaseBranch);
        var originalTip = repo.Git("rev-parse", "HEAD");
        await using var store = new SqliteRunStore(Path.Combine(repo.Root, "runs.db"), TimeProvider.System);
        await store.InitializeAsync();
        var context = await NewContextAsync(store, repo.Path);
        var branch = $"cfactory/run-{context.Run.Id}";
        var workspace = await new GitWorkspaceProvider().CreateAsync(repo.Path, BaseBranch,
            repo.WorktreePath($"run-{context.Run.Id}"), branch, CancellationToken.None);
        await store.SetRunWorkspaceAsync(context.Run.Id, branch, workspace.Path);
        repo.Git("commit", "--quiet", "--allow-empty", "-m", "newer local base");
        var head = Commit(workspace.Path, "legacy run work", "--allow-empty");

        var saved = Assert.IsType<Run>(await store.GetRunAsync(context.Run.Id));
        Assert.Null(saved.BaseCommit);
        var reopened = new RunContext(saved, repo.Path);
        var result = await CreateStep(repo, repo.Path, store).ExecuteAsync(reopened, IgnoreOutput, CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal(originalTip, Assert.IsType<Workspace>(reopened.Workspace).BaseCommit);
        Assert.Equal(head, TempRepo.Run(workspace.Path, "rev-parse", "HEAD"));
        Assert.Null((await store.GetRunAsync(saved.Id))!.BaseCommit);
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
        var tip = Commit(writer, "advance remote branch");
        TempRepo.Run(writer, "push", "--quiet", "origin", $"HEAD:{destination}");
        return tip;
    }

    private static string Commit(string path, string message, params string[] options)
    {
        TempRepo.Run(path, ["-c", "user.name=" + TempRepo.UserName, "-c", "user.email=" + TempRepo.UserEmail,
            "-c", "commit.gpgsign=false", "commit", "--quiet", "-m", message, .. options]);
        return TempRepo.Run(path, "rev-parse", "HEAD");
    }

    private static PrepareWorkspaceStep CreateStep(TempRepo repo, string target, IRunStore store) =>
        new(store, new GitWorkspaceProvider(), new FactoryConfig
        {
            Repos = new() { ["r"] = new RepoConfig { Path = target, BaseBranch = BaseBranch } },
        }, repo.WorktreeRoot);

    private static async Task<RunContext> NewContextAsync(IRunStore store, string target) =>
        new(await store.AddRunAsync("text", "prepare", PbiSnapshot.Create("PBI"), "r", target), target);

    private static Task IgnoreOutput(string stream, string line) => Task.CompletedTask;
}
