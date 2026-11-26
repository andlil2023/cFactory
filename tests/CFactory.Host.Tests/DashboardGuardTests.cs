using System.Diagnostics;
using System.Net;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Host;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

/// <summary>Cross-site and rebinding protection on the dashboard, and the one-factory-at-a-time hub policy.</summary>
public class DashboardGuardTests
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(100);

    private sealed class WarningCounter : ILogger<DashboardLink>
    {
        public int Warnings;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Interlocked.Increment(ref Warnings);
        }
    }

    private static async Task WaitForAsync(Func<bool> condition, string what, int seconds = 20)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Hub_connection_carrying_Origin_is_refused()
    {
        await using var hub = await HubHost.StartAsync();
        await using var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(hub.Url, HubContract.Path), o => o.Headers["Origin"] = "http://evil.example")
            .Build();

        await Assert.ThrowsAnyAsync<Exception>(() => connection.StartAsync());
        Assert.False(hub.Store.FactoryConnected);
    }

    [Fact]
    public async Task Hub_connection_without_Origin_is_accepted()
    {
        await using var hub = await HubHost.StartAsync();
        await using var connection = new HubConnectionBuilder().WithUrl(new Uri(hub.Url, HubContract.Path)).Build();

        await connection.StartAsync();
        Assert.Equal(HubConnectionState.Connected, connection.State);
    }

    [Fact]
    public async Task RunChanged_and_OutputAppended_from_a_non_current_connection_are_ignored()
    {
        await using var hub = await HubHost.StartAsync();
        var runs = new InMemoryRunStore();
        runs.SeedRun("real", "text", RunState.Queued);
        var link = new DashboardLink(hub.Url, runs, FastRetry);
        await link.StartAsync(CancellationToken.None);
        await using var intruder = new HubConnectionBuilder().WithUrl(new Uri(hub.Url, HubContract.Path)).Build();
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
            var outputs = 0;
            hub.Store.OutputAppended += (_, _) => Interlocked.Increment(ref outputs);
            await intruder.StartAsync();

            var now = DateTimeOffset.UtcNow;
            var fake = new RunDto(99, "text", "intruder", "Queued", null, "", now, null, null, null, 0, 0);
            await intruder.SendAsync(HubContract.RunChanged, fake);
            await intruder.SendAsync(HubContract.OutputAppended, 99L, new OutputEventDto(1, 1, now, "text", "x"));
            // A message from the real factory sent afterwards is processed after the intruder's: use it as the barrier.
            var real = runs.SeedRun("barrier", "text", RunState.Queued);
            await link.RunChangedAsync(real);
            await WaitForAsync(() => hub.Store.Queue.Any(r => r.Title == "barrier"), "barrier arrived");

            Assert.DoesNotContain(hub.Store.Queue, r => r.Id == 99);
            Assert.Equal(0, outputs);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Second_factory_is_refused_while_first_is_connected_and_accepted_after_it_leaves()
    {
        await using var hub = await HubHost.StartAsync();
        var first = new InMemoryRunStore();
        first.SeedRun("from first", "text", RunState.Queued);
        var second = new InMemoryRunStore();
        second.SeedRun("from second", "text", RunState.Queued);

        var firstLink = new DashboardLink(hub.Url, first, FastRetry);
        await firstLink.StartAsync(CancellationToken.None);
        var secondLogger = new WarningCounter();
        var secondLink = new DashboardLink(hub.Url, second, FastRetry, secondLogger);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "first connected");
            var generation = hub.Store.ConnectionGeneration;

            await secondLink.StartAsync(CancellationToken.None);
            await Task.Delay(1500); // several refused attempts

            Assert.Equal(["from first"], hub.Store.Queue.Select(r => r.Title));
            Assert.Equal(generation, hub.Store.ConnectionGeneration);
            Assert.True(secondLogger.Warnings <= 1, $"{secondLogger.Warnings} warnings logged");

            await firstLink.StopAsync(CancellationToken.None);

            await WaitForAsync(() => hub.Store.Queue.Any(r => r.Title == "from second"), "second accepted");
            Assert.True(hub.Store.ConnectionGeneration > generation);
        }
        finally
        {
            await secondLink.StopAsync(CancellationToken.None);
            await firstLink.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Link_reconnecting_after_a_clean_disconnect_is_accepted_at_once()
    {
        await using var hub = await HubHost.StartAsync();
        var runs = new InMemoryRunStore();
        runs.SeedRun("r", "text", RunState.Queued);

        var link = new DashboardLink(hub.Url, runs, FastRetry);
        await link.StartAsync(CancellationToken.None);
        await WaitForAsync(() => hub.Store.FactoryConnected, "connected");
        await link.StopAsync(CancellationToken.None);
        await WaitForAsync(() => !hub.Store.FactoryConnected, "disconnected");

        var again = new DashboardLink(hub.Url, runs, FastRetry);
        await again.StartAsync(CancellationToken.None);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected && hub.Store.Queue.Count == 1, "accepted again", seconds: 5);
        }
        finally
        {
            await again.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Dashboard_process_filters_hosts_and_hub_origin_but_not_blazor()
    {
        var port = TestPorts.Free();
        var dll = Path.Combine(AppContext.BaseDirectory, "CFactory.Dashboard.dll");
        var info = new ProcessStartInfo("dotnet", $"\"{dll}\"")
        {
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
        info.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        using var process = Process.Start(info)!;
        process.OutputDataReceived += (_, _) => { };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
            await WaitForAsync(() =>
            {
                try { return http.GetAsync("/healthz").GetAwaiter().GetResult().IsSuccessStatusCode; }
                catch (HttpRequestException) { return false; }
            }, "dashboard up");

            async Task<HttpStatusCode> SendAsync(HttpMethod method, string path, string? host = null, string? origin = null)
            {
                var request = new HttpRequestMessage(method, path);
                if (host is not null) request.Headers.Host = host;
                if (origin is not null) request.Headers.Add("Origin", origin);
                return (await http.SendAsync(request)).StatusCode;
            }

            Assert.Equal(HttpStatusCode.BadRequest, await SendAsync(HttpMethod.Get, "/healthz", host: "evil.example"));
            Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, "/healthz", host: $"localhost:{port}"));
            Assert.Equal(HttpStatusCode.OK, await SendAsync(HttpMethod.Get, "/healthz", host: $"127.0.0.1:{port}"));
            Assert.Equal(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, HubContract.Path + "/negotiate?negotiateVersion=1", origin: "http://evil.example"));
            Assert.Equal(HttpStatusCode.OK,
                await SendAsync(HttpMethod.Post, HubContract.Path + "/negotiate?negotiateVersion=1"));
            Assert.NotEqual(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", origin: $"http://127.0.0.1:{port}"));
            Assert.NotEqual(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1"));
            Assert.Equal(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", origin: "http://evil.example"));
            Assert.Equal(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", origin: $"http://127.0.0.1:{port + 1}"));
            Assert.NotEqual(HttpStatusCode.Forbidden,
                await SendAsync(HttpMethod.Post, "/_blazor/negotiate?negotiateVersion=1", host: $"localhost:{port}", origin: $"http://localhost:{port}"));
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
    }
}
