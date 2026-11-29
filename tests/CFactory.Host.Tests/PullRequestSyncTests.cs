using CFactory.Core;
using CFactory.Core.Tests;
using System.Text.Json;

namespace CFactory.Host.Tests;

public sealed class PullRequestSyncTests
{
    internal sealed class Cli : ICommandRunner
    {
        public List<CommandRequest> Requests { get; } = [];
        public string Output { get; set; } = "";
        public string Diagnostics { get; set; } = "";
        public int? Exit { get; set; } = 0;
        public Exception? Error { get; set; }
        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Requests.Add(request);
            if (Error is not null) throw Error;
            if (!request.StandardOutputOnly && Diagnostics.Length > 0) await onLine(Diagnostics);
            await onLine(Output);
            return new(Exit, Exit is null, TimeSpan.Zero);
        }
    }
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-06-01T10:00:00Z");
    }
    internal static string Payload(bool github, string state, bool draft, string? time = null) => github
        ? JsonSerializer.Serialize(new { number = 42, url = "https://github.com/owner/repo/pull/42", state, isDraft = draft, mergedAt = time })
        : JsonSerializer.Serialize(new { pullRequestId = 42, repository = new { webUrl = "https://dev.azure.com/org/project/_git/repo" }, status = state, isDraft = draft, closedDate = time });

    internal static async Task<Run> Seed(IRunStore store, bool github)
    {
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("body"), hostingProvider: github ? GitHosting.GitHub : GitHosting.AzureDevOps,
            githubRepository: github ? "owner/repo" : null);
        return await store.SetRunPullRequestAsync(run.Id, 42, github ? "https://github.com/owner/repo/pull/42" : "https://dev.azure.com/org/project/_git/repo/pullrequest/42");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provider_diagnostics_do_not_contaminate_json(bool github)
    {
        var store = new InMemoryRunStore();
        var run = await Seed(store, github);
        var cli = new Cli
        {
            Output = Payload(github, github ? "OPEN" : "active", false),
            Diagnostics = "WARNING: extension diagnostic SECRET"
        };
        var observed = (await new PullRequestSync(store, cli).SyncAsync(run.Id))!;
        Assert.True(Assert.Single(cli.Requests).StandardOutputOnly);
        Assert.Equal("open", observed.PullRequestStatus);
        Assert.NotNull(observed.PullRequestSyncedAt);
        Assert.Equal(observed, await store.GetRunAsync(run.Id));
        Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(new DtoMapper().ToDto(observed, [])));
    }

    [Theory]
    [InlineData(true, "OPEN", false, "open")]
    [InlineData(true, "OPEN", true, "draft")]
    [InlineData(true, "MERGED", true, "merged")]
    [InlineData(true, "CLOSED", true, "closed")]
    [InlineData(false, "active", false, "open")]
    [InlineData(false, "active", true, "draft")]
    [InlineData(false, "completed", true, "merged")]
    [InlineData(false, "abandoned", true, "closed")]
    public async Task Maps_status_and_only_reads_saved_destination(bool github, string state, bool draft, string expected)
    {
        var store = new InMemoryRunStore();
        var original = await Seed(store, github);
        Assert.Null(original.PullRequestStatus);
        var cli = new Cli { Output = Payload(github, state, draft, "2025-01-01T01:02:03Z") };
        var clock = new Clock();
        var observed = (await new PullRequestSync(store, cli, clock).SyncAsync(original.Id))!;
        Assert.Equal(expected, observed.PullRequestStatus);
        Assert.Equal(clock.GetUtcNow(), observed.PullRequestSyncedAt);
        Assert.Equal(expected == "merged" ? DateTimeOffset.Parse("2025-01-01T01:02:03Z") : (DateTimeOffset?)null, observed.PullRequestMergedAt);
        Assert.Equal(original, observed with { PullRequestStatus = null, PullRequestMergedAt = null, PullRequestSyncedAt = null });
        var request = Assert.Single(cli.Requests);
        Assert.Equal(github ? "gh" : "az", request.FileName);
        Assert.Equal(github
            ? new[] { "pr", "view", "42", "--repo", "github.com/owner/repo", "--json", "number,url,state,isDraft,mergedAt" }
            : new[] { "repos", "pr", "show", "--id", "42", "--organization", "https://dev.azure.com/org", "--output", "json" }, request.Args);
        Assert.Null(request.Env);
        Assert.Equal(expected, new DtoMapper().ToDto(observed, []).PullRequestStatus);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Failures_preserve_entire_previous_observation_and_redact_output(bool github)
    {
        var store = new InMemoryRunStore();
        var run = await Seed(store, github);
        var before = await store.SetRunPullRequestObservationAsync(run.Id, "merged", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow);
        var cli = new Cli();
        var service = new PullRequestSync(store, cli);
        foreach (var failure in new[] { "exit", "timeout", "start", "cancel", "json", "identity", "status", "type", "missing", "timestamp" })
        {
            cli.Exit = failure == "exit" ? 1 : failure == "timeout" ? null : 0;
            cli.Error = failure == "start" ? new CommandStartException("SECRET") : failure == "cancel" ? new OperationCanceledException() : null;
            cli.Output = failure switch
            {
                "identity" => Payload(github, github ? "OPEN" : "active", false).Replace("42", "43"),
                "status" => Payload(github, "SECRET", false),
                "type" => Payload(github, github ? "OPEN" : "active", false).Replace("false", "\"SECRET\""),
                "missing" => "{}",
                "timestamp" => Payload(github, github ? "MERGED" : "completed", false, "SECRET"),
                _ => "SECRET"
            };
            if (failure == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => service.SyncAsync(run.Id));
            else
            {
                var ex = await Assert.ThrowsAsync<PullRequestFailedException>(() => service.SyncAsync(run.Id));
                Assert.DoesNotContain("SECRET", ex.Message);
                Assert.Contains("Check", ex.Message);
            }
            Assert.Equal(before, await store.GetRunAsync(run.Id));
        }
        cli.Exit = 0;
        cli.Error = null;
        cli.Output = Payload(github, github ? "MERGED" : "completed", false);
        Assert.Null((await service.SyncAsync(run.Id))!.PullRequestMergedAt);
    }

    [Theory]
    [InlineData(true, "owner/repo", "other/repo")]
    [InlineData(true, "/pull/42", "/pull/43")]
    [InlineData(false, "dev.azure.com/org/", "dev.azure.com/other/")]
    [InlineData(false, "/project/", "/other/")]
    [InlineData(false, "_git/repo", "_git/other")]
    public async Task Returned_destination_must_match_saved_destination(bool github, string from, string to)
    {
        var store = new InMemoryRunStore();
        var run = await Seed(store, github);
        var before = await store.SetRunPullRequestObservationAsync(run.Id, "open", null, DateTimeOffset.UtcNow);
        var cli = new Cli { Output = Payload(github, github ? "OPEN" : "active", false).Replace(from, to) };
        await Assert.ThrowsAsync<PullRequestFailedException>(() => new PullRequestSync(store, cli).SyncAsync(run.Id));
        Assert.Equal(before, await store.GetRunAsync(run.Id));
    }

    [Fact]
    public async Task Legacy_Azure_host_uses_explicit_saved_organization()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.SetRunPullRequestAsync(run.Id, 42, "https://org.visualstudio.com/project/_git/repo/pullrequest/42");
        var cli = new Cli { Output = Payload(false, "completed", false) };
        Assert.Equal("merged", (await new PullRequestSync(store, cli).SyncAsync(run.Id))!.PullRequestStatus);
        Assert.Contains("https://dev.azure.com/org", Assert.Single(cli.Requests).Args);
    }

    [Theory]
    [InlineData("github", "owner/repo", "https://github.com/other/repo/pull/42")]
    [InlineData("github", null, "https://github.com/owner/repo/pull/42")]
    [InlineData("github", "owner/repo", "https://github.com/owner/repo/pull/43")]
    [InlineData("azure-devops", null, "https://user:SECRET@dev.azure.com/o/p/_git/r/pullrequest/42")]
    [InlineData("azure-devops", null, "https://github.com/owner/repo/pull/42")]
    [InlineData("unknown", null, "https://github.com/owner/repo/pull/42")]
    public async Task Invalid_saved_reference_never_starts_a_command(string provider, string? repo, string url)
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), hostingProvider: provider, githubRepository: repo);
        var cli = new Cli();
        var sync = new PullRequestSync(store, cli);
        Assert.Null(await sync.SyncAsync(999));
        await Assert.ThrowsAsync<PullRequestRefusedException>(() => sync.SyncAsync(run.Id));
        await store.SetRunPullRequestAsync(run.Id, 42, url);
        var ex = await Assert.ThrowsAsync<PullRequestRefusedException>(() => sync.SyncAsync(run.Id));
        Assert.DoesNotContain("SECRET", ex.Message);
        Assert.Empty(cli.Requests);
    }
}
