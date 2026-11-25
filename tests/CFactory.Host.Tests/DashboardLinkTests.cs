using System.Diagnostics;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

/// <summary>The real dashboard hub and state store, hosted in-process on a loopback port.</summary>
public sealed class HubHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HubHost(WebApplication app, int port, FactoryStateStore store)
    {
        _app = app;
        Port = port;
        Store = store;
    }

    public int Port { get; }
    public FactoryStateStore Store { get; }
    public Uri Url => new($"http://127.0.0.1:{Port}");

    public static async Task<HubHost> StartAsync(int? port = null)
    {
        var actualPort = port ?? TestPorts.Free();
        var builder = WebApplication.CreateBuilder();
        // As FactoryApp.Build does: environment variables (LoopbackTests sets some) must not widen the listener.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls($"http://127.0.0.1:{actualPort}");
        builder.Logging.ClearProviders();
        builder.Services.AddFactoryHub();
        var app = builder.Build();
        app.UseFactoryHubGuard();
        app.MapFactoryHub();
        await app.StartAsync();
        return new HubHost(app, actualPort, app.Services.GetRequiredService<FactoryStateStore>());
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class DashboardLinkTests
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(100);

    private static async Task<DashboardLink> StartLinkAsync(Uri url, IRunStore store)
    {
        var link = new DashboardLink(url, store, FastRetry);
        await link.StartAsync(CancellationToken.None);
        return link;
    }

    private static async Task WaitForAsync(Func<bool> condition, string what, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Connect_sends_full_state()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("queued one", "text a", RunState.Queued);
        var running = runs.SeedRun("running one", "text b", RunState.Running);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            Assert.Equal(Environment.MachineName, hub.Store.MachineName);
            Assert.Equal(["queued one"], hub.Store.Queue.Select(r => r.Title));
            Assert.Equal([running.Id], hub.Store.Active.Select(r => r.Id));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RunChanged_reaches_store()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var updated = await runs.SetRunStateAsync(run.Id, RunState.Running);
            await link.RunChangedAsync(updated);

            await WaitForAsync(() => hub.Store.Active.Any(r => r.Id == run.Id), "run active");
            Assert.Empty(hub.Store.Queue);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_run_change_carries_the_task_counts()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await runs.AddTasksAsync(run.Id, 1, [new TaskDraft("a", "d", ["c"], []), new TaskDraft("b", "d", ["c"], [])]);
        await runs.SetTaskDoneAsync(run.Id, 1, "abc", []);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var updated = await runs.SetRunStateAsync(run.Id, RunState.Running);
            await link.RunChangedAsync(updated);

            await WaitForAsync(() => hub.Store.Active.Any(r => r.Id == run.Id && r.TaskCount == 2), "task count sent");
            Assert.Equal(1, hub.Store.Active.Single(r => r.Id == run.Id).TasksDone);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecutionChanged_resends_owning_run_with_model()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
            await link.ExecutionChangedAsync(execution);

            await WaitForAsync(() => hub.Store.Queue.Any(r => r.Model == "opus"), "model shown");
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Output_reaches_store_in_order()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Running);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
            var log = new List<string>();
            var gate = new object();
            hub.Store.OutputAppended += (_, o) => { lock (gate) log.Add($"o{o.Seq}"); };
            hub.Store.Changed += () => { lock (gate) log.Add("c"); };

            await link.OutputAppendedAsync(run.Id, await runs.AppendOutputAsync(execution.Id, "text", "one"));
            await link.RunChangedAsync(run);
            for (var i = 0; i < 20; i++)
                await link.OutputAppendedAsync(run.Id, await runs.AppendOutputAsync(execution.Id, "text", $"line {i}"));

            await WaitForAsync(() => { lock (gate) return log.Count == 22; }, "all events");
            string[] expected = ["o1", "c", .. Enumerable.Range(2, 20).Select(i => $"o{i}")];
            lock (gate) Assert.Equal(expected, log);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Detail_request_roundtrips()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "snapshot body", RunState.Running);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        await runs.AppendOutputAsync(execution.Id, "text", "first");
        await runs.AppendOutputAsync(execution.Id, "text", "second");
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var detail = await hub.Store.GetRunDetailAsync(run.Id);

            Assert.NotNull(detail);
            Assert.Equal(run.Id, detail.Run.Id);
            Assert.Equal("snapshot body", detail.SnapshotText);
            Assert.Single(detail.Executions);
            Assert.Equal(["first", "second"], detail.Output.Select(o => o.Text));
            Assert.Null(await hub.Store.GetRunDetailAsync(999));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Notifier_does_not_throw_or_block_when_dashboard_is_down()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        var output = new OutputEvent(execution.Id, 1, DateTimeOffset.UtcNow, "text", "x");
        var link = await StartLinkAsync(new Uri($"http://localhost:{TestPorts.Free()}"), runs);
        try
        {
            // Both before the first connect attempt has failed and after several have.
            for (var round = 0; round < 2; round++)
            {
                foreach (var call in new Func<Task>[]
                {
                    () => link.RunChangedAsync(run),
                    () => link.ExecutionChangedAsync(execution),
                    () => link.OutputAppendedAsync(run.Id, output),
                })
                {
                    var clock = Stopwatch.StartNew();
                    await call();
                    Assert.True(clock.ElapsedMilliseconds < 100, $"call took {clock.ElapsedMilliseconds} ms");
                }
                await Task.Delay(500);
            }
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reconnects_and_resends_state_after_dashboard_restart()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("first", "text", RunState.Queued);
        var hub = await HubHost.StartAsync();
        var port = hub.Port;
        var link = await StartLinkAsync(hub.Url, runs);
        HubHost? second = null;
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            await hub.DisposeAsync();
            runs.SeedRun("added while down", "text", RunState.Queued);
            second = await HubHost.StartAsync(port);

            await WaitForAsync(() => second.Store.FactoryConnected && second.Store.Queue.Count == 2, "state resent");
            Assert.Contains(second.Store.Queue, r => r.Title == "added while down");
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
            if (second is not null) await second.DisposeAsync();
        }
    }

    [Fact]
    public async Task Dashboard_flags_disconnect_when_factory_stops()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

        await link.StopAsync(CancellationToken.None);

        await WaitForAsync(() => !hub.Store.FactoryConnected, "disconnect flagged");
        Assert.Single(hub.Store.Queue);
    }
}
