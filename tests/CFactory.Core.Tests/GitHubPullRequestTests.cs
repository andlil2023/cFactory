namespace CFactory.Core.Tests;

public sealed class GitHubPullRequestTests
{
    private const string Origin = "git remote get-url --push --all origin";
    private const string Issue = "https://github.com/acme/widgets/issues/7";
    private const string Pr = "https://github.com/acme/widgets/pull/42";
    private const string Auth = "gh auth status --hostname github.com";
    private const string AzureOrigin = "git@ssh.dev.azure.com:v3/org/proj/widgets";

    private static FactoryConfig Config(string? identity = "acme/widgets", string provider = GitHosting.GitHub) => new()
    {
        Repos = new() { ["widgets"] = new() { Path = "C:/r", BaseBranch = "develop", HostingProvider = provider, GitHubRepository = identity } },
    };

    private static async Task<(InMemoryRunStore Store, long Id)> SeedAsync(string source = Issue, string provider = GitHosting.GitHub)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync(source, "Fix login", PbiSnapshot.Create("b"), "widgets", "C:/r",
            hostingProvider: provider, githubRepository: provider == GitHosting.GitHub ? "acme/widgets" : null);
        await store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", "C:/w");
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        return (store, run.Id);
    }

    [Theory]
    [InlineData("https://github.com/Acme/Widgets.git")]
    [InlineData("git@github.com:Acme/Widgets.git")]
    [InlineData("ssh://git@github.com:22/Acme/Widgets")]
    public async Task Opens_draft_with_evidence_and_a_non_closing_issue_reference(string remote)
    {
        var (store, id) = await SeedAsync();
        var commands = new GitHubCommands(new FakeCommandRunner().On(Origin, FakeCommand.Pass(remote)), Pr);
        var run = await new PullRequestService(store, commands, Config()).OpenAsync(id,
            () => Task.FromResult("## Evidence\nValidated\nFixes #7"));
        Assert.Equal((42L, Pr), (run!.PullRequestId, run.PullRequestUrl));
        Assert.Equal([Origin, Auth, $"git push origin cfactory/run-{id}"], commands.Inner.CommandLines);
        Assert.Equal(["pr", "create", "--draft", "--repo", "github.com/acme/widgets", "--head", $"cfactory/run-{id}",
            "--base", "develop", "--title", "Fix login", "--body-file"], commands.Create!.Args.Take(12).ToArray());
        Assert.Contains("## Evidence\nValidated", commands.Body);
        Assert.Contains("Refs " + Issue, commands.Body);
        Assert.DoesNotContain("Fixes #7", commands.Body);
        Assert.False(File.Exists(commands.Create.Args.Last()));
    }

    [Theory]
    [InlineData("https://github.com/acme/other.git")]
    [InlineData("https://github.com.evil/acme/widgets.git")]
    [InlineData(AzureOrigin)]
    [InlineData("https://github.com/acme/widgets.git\nhttps://github.com/acme/other.git")]
    public async Task GitHub_refuses_an_unexpected_push_remote_before_pushing(string remote)
    {
        var (store, id) = await SeedAsync();
        var commands = new FakeCommandRunner().On(Origin, FakeCommand.Pass(remote));
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config())
            .OpenAsync(id, () => Task.FromResult("evidence")));
        Assert.Contains("Nothing was pushed", ex.Message);
        Assert.Equal([Origin], commands.CommandLines);
    }

    [Fact]
    public async Task Azure_provider_also_refuses_a_github_push_remote()
    {
        var (store, id) = await SeedAsync("pbi:7", GitHosting.AzureDevOps);
        var commands = new FakeCommandRunner().On(Origin, FakeCommand.Pass("git@github.com:acme/widgets.git"));
        await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config(null, GitHosting.AzureDevOps))
            .OpenAsync(id, () => Task.FromResult("evidence")));
        Assert.Equal([Origin], commands.CommandLines);
    }

    [Fact]
    public async Task A_changed_repository_mapping_does_not_redirect_an_old_run()
    {
        var (store, id) = await SeedAsync();
        var commands = new FakeCommandRunner();
        await Assert.ThrowsAsync<PullRequestRefusedException>(() => new PullRequestService(store, commands, Config("acme/other"))
            .OpenAsync(id, () => Task.FromResult("evidence")));
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Missing_GitHub_auth_is_detected_before_a_push()
    {
        var (store, id) = await SeedAsync();
        var commands = new FakeCommandRunner().On(Origin, FakeCommand.Pass("git@github.com:acme/widgets.git"))
            .On(Auth, FakeCommand.Fail(1, "private login diagnostic"));
        var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() => new PullRequestService(store, commands, Config())
            .OpenAsync(id, () => Task.FromResult("evidence")));
        Assert.Equal([Origin, Auth], commands.CommandLines);
        Assert.Contains("gh auth login", ex.Message);
        Assert.DoesNotContain("private login diagnostic", ex.Message);
    }

    [Fact]
    public async Task PR_response_for_a_different_repository_is_not_stored()
    {
        var (store, id) = await SeedAsync();
        var commands = new GitHubCommands(new FakeCommandRunner().On(Origin, FakeCommand.Pass("git@github.com:acme/widgets.git")),
            "https://github.com/different/repository/pull/42");
        await Assert.ThrowsAsync<PullRequestFailedException>(() => new PullRequestService(store, commands, Config())
            .OpenAsync(id, () => Task.FromResult("evidence")));
        Assert.Null((await store.GetRunAsync(id))!.PullRequestUrl);
    }

    private sealed class GitHubCommands(FakeCommandRunner inner, string response) : ICommandRunner
    {
        public FakeCommandRunner Inner => inner;
        public CommandRequest? Create { get; private set; }
        public string? Body { get; private set; }

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            if (request.FileName != "gh" || request.Args[0] != "pr")
                return await inner.RunAsync(request, onLine, ct);
            Create = request;
            Body = await File.ReadAllTextAsync(request.Args.Last(), ct);
            await onLine(response);
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }
}
