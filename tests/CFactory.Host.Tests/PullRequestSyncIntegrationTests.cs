using System.Net;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace CFactory.Host.Tests;

public sealed class PullRequestSyncIntegrationTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_client_and_cli_request_updates_only_one_run_and_notifies_dashboard(bool github)
    {
        await using var hub = await HubHost.StartAsync();
        var cli = new PullRequestSyncTests.Cli { Output = PullRequestSyncTests.Payload(github, github ? "OPEN" : "active", true) };
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: cli,
            inspectionOnly: true, notifiers: store => [new DashboardLink(hub.Url, store, TimeSpan.FromMilliseconds(100))]);
        var run = await PullRequestSyncTests.Seed(factory.Store, github);
        var other = await PullRequestSyncTests.Seed(factory.Store, github);
        using var client = new FactoryClient(factory.Config.ApiPort);
        Assert.Null(await client.SyncPullRequestAsync(999));
        var noPr = await factory.Store.AddRunAsync("text", "no PR", PbiSnapshot.Create("b"));
        var refused = await Assert.ThrowsAsync<FactoryApiException>(() => client.SyncPullRequestAsync(noPr.Id));
        Assert.Contains("saved pull request", refused.Message);
        Assert.Empty(cli.Requests);
        var synced = (await client.SyncPullRequestAsync(run.Id))!;
        Assert.Equal("draft", synced.PullRequestStatus);
        Assert.NotNull(synced.PullRequestSyncedAt);
        Assert.Equal(other, await factory.Store.GetRunAsync(other.Id));
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (!hub.Store.Queue.Any(r => r.Id == run.Id && r.PullRequestStatus == "draft"))
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("PR observation did not reach dashboard.");
            await Task.Delay(20);
        }
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(factory.Directory, output, error, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new FakeWorkspaceProvider(), TimeProvider.System);
        Assert.Equal(ExitCodes.Ok, await Commands.RunAsync(["pr-sync", run.Id.ToString()], context));
        Assert.Contains("draft", output.ToString());
        Assert.Contains("last successful sync:", output.ToString());
        Assert.Equal("", error.ToString());
        cli.Output = "SECRET";
        Assert.Equal(ExitCodes.Error, await Commands.RunAsync(["pr-sync", run.Id.ToString()], context));
        Assert.DoesNotContain("SECRET", error.ToString());
        Assert.Contains("Check", error.ToString());
        Assert.Equal("draft", (await factory.Store.GetRunAsync(run.Id))!.PullRequestStatus);
        Assert.Equal(other, await factory.Store.GetRunAsync(other.Id));
    }

    private sealed class NoJs : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => ValueTask.FromResult(default(TValue)!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken ct, object?[]? args) => ValueTask.FromResult(default(TValue)!);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("draft")]
    [InlineData("open")]
    [InlineData("merged")]
    [InlineData("closed")]
    public async Task Detail_renders_unknown_and_each_saved_observation(string? status)
    {
        var runs = new InMemoryRunStore();
        var run = await PullRequestSyncTests.Seed(runs, true);
        if (status is not null)
            run = await runs.SetRunPullRequestObservationAsync(run.Id, status, null, DateTimeOffset.Parse("2026-01-02T03:04:05Z"));
        var state = new FactoryStateStore();
        state.Apply(new DtoMapper().ToDto(run, []));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(state);
        services.AddSingleton<IRunDetailSource>(state);
        services.AddSingleton<IRunActionSource>(state);
        services.AddSingleton<IJSRuntime>(new NoJs());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var root = await renderer.RenderComponentAsync<RunDetail>(ParameterView.FromDictionary(new Dictionary<string, object?> { ["Id"] = run.Id }));
            var html = root.ToHtmlString();
            Assert.Contains(status ?? "unknown", html);
            Assert.Contains(status is null ? "never" : "2026-01-02T03:04:05", html);
            Assert.Contains("pull-request-link", html);
            state.Apply(new DtoMapper().ToDto(run with { PullRequestStatus = "merged", PullRequestMergedAt = DateTimeOffset.Parse("2025-05-06T07:08:09Z"), PullRequestSyncedAt = DateTimeOffset.Parse("2026-02-03T04:05:06Z") }, []));
            var updated = root.ToHtmlString();
            Assert.Contains("merged", updated);
            Assert.Contains("2025-05-06T07:08:09", updated);
            Assert.Contains("2026-02-03T04:05:06", updated);
        });
    }
}
