using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public sealed class GitHubSubmissionTests
{
    private const string Url = "https://github.com/acme/widgets/issues/23";
    private const string IssueCommand = "gh issue view 23 --repo github.com/acme/widgets --json number,title,body,url";
    private const string IssueData = """{"number":23,"title":"Update the widget","body":"Exact line ä.\r\n\n- [ ] example","url":"https://github.com/Acme/Widgets/issues/23"}""";

    private static Dictionary<string, RepoConfig> Repos() => new()
    {
        ["widgets"] = new()
        {
            Path = Path.Combine(Path.GetTempPath(), "cfactory-fake-gh"),
            HostingProvider = GitHosting.GitHub, GitHubRepository = "Acme/Widgets", Review = false, Investigate = false,
        },
        ["legacy"] = new() { Path = Path.Combine(Path.GetTempPath(), "cfactory-fake-az") },
    };

    [Theory]
    [InlineData("23", "widgets")]
    [InlineData(Url, "widgets")]
    [InlineData(Url, null)]
    public async Task Queues_a_GitHub_issue_with_a_frozen_snapshot_and_the_selected_repository(string issue, string? repo)
    {
        var commands = new FakeCommandRunner().On(IssueCommand, FakeCommand.Pass(IssueData));
        var repos = Repos();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: repos, commands: commands);
        var client = new FactoryClient(factory.Config.ApiPort);
        using (client)
        {
            var created = await client.SubmitGitHubIssueAsync(new SubmitGitHubIssueRequest(issue, repo));
            Assert.Equal(GitHosting.GitHub, created.HostingProvider);
            Assert.Equal("acme/widgets", created.GitHubRepository);
            Assert.Equal(repo, created.Repo);
            Assert.Equal(Url, created.Source);
            var run = await factory.Store.GetRunAsync(created.Id);
            Assert.Equal("Update the widget", run!.Title);
            Assert.Equal($"# GitHub issue #23: Update the widget\n\n{Url}\n\nExact line ä.\r\n\n- [ ] example", run.Snapshot.Text);
            Assert.True(run.Snapshot.IsIntact());
            Assert.Equal([IssueCommand], commands.CommandLines);
        }
    }

    [Theory]
    [InlineData("23", null)]
    [InlineData("0", "widgets")]
    [InlineData("https://github.com/acme/other/issues/23", "widgets")]
    [InlineData("https://github.com.evil/acme/widgets/issues/23", null)]
    [InlineData("https://github.com/acme/widgets/pull/23", null)]
    [InlineData("https://fake.token@github.com/acme/widgets/issues/23", null)]
    [InlineData(Url, "legacy")]
    [InlineData(Url, "missing")]
    public async Task Rejects_bad_issue_or_repository_before_calling_GitHub(string issue, string? repo)
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos(), commands: commands);
        var response = await factory.Http.PostAsJsonAsync("/api/runs/github-issue", new SubmitGitHubIssueRequest(issue, repo));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(commands.Requests);
        Assert.Empty(await factory.Store.ListRunsAsync());
    }

    [Theory]
    [InlineData("""{"number":999,"title":"Wrong issue","body":"","url":"https://github.com/Acme/Widgets/issues/999"}""")]
    [InlineData("""{"number":23,"title":"Wrong repo","body":"","url":"https://github.com/Acme/other/issues/23"}""")]
    [InlineData("not JSON")]
    public async Task Bad_issue_response_does_not_queue_a_run(string json)
    {
        var commands = new FakeCommandRunner().On(IssueCommand, FakeCommand.Pass(json));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos(), commands: commands);
        var response = await factory.Http.PostAsJsonAsync("/api/runs/github-issue", new SubmitGitHubIssueRequest(Url));
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Empty(await factory.Store.ListRunsAsync());
    }

    [Fact]
    public async Task Azure_PBI_cannot_be_targeted_at_a_GitHub_repository()
    {
        var commands = new FakeCommandRunner();
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos(), commands: commands);
        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("pbi:23", "PBI", "body", "widgets"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(commands.Requests);
        Assert.Empty(await factory.Store.ListRunsAsync());
    }

    [Fact]
    public async Task Cli_submits_the_GitHub_issue_using_the_running_factory()
    {
        var commands = new FakeCommandRunner().On(IssueCommand, FakeCommand.Pass(IssueData));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos(), commands: commands);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => throw new InvalidOperationException(), _ => throw new InvalidOperationException(), TimeProvider.System);
        Assert.Equal(0, await Commands.RunAsync(["submit", "--issue", "23", "--repo", "widgets"], context));
        Assert.Contains("Queued run #1: Update the widget", stdout.ToString());
        Assert.Empty(stderr.ToString());

        Assert.Equal(1, await Commands.RunAsync(["submit", "--issue", "23", "--text", "conflict"], context));
        Assert.Contains("--issue cannot be combined", stderr.ToString());
        Assert.Single(await factory.Store.ListRunsAsync());
    }
}
