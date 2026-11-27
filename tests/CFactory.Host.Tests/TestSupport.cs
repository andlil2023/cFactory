using System.Net;
using System.Net.Sockets;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Host;
using CFactory.Storage;
using Microsoft.AspNetCore.Builder;

namespace CFactory.Host.Tests;

/// <summary>
/// Writes one summary line, then either finishes or (Hold) waits until cancelled. A review agent approves the change;
/// an investigator finds the PBI clear.
/// </summary>
public sealed class FakeAgentRunner : IAgentRunner
{
    private const string Approval = "{\"summary\":\"Fine.\",\"findings\":[]}";

    private const string FinalApproval =
        """{"approved":true,"summary":"Fine.","criteria":[{"id":"AC1","met":true,"reason":"done"}],"findings":[]}""";

    private const string ClearInvestigation =
        """{"summary":"Investigated.","criteria":[{"id":"AC1","text":"The PBI is done.","check":"review"}],"gaps":[]}""";

    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Hold { get; init; }
    public Task Started => _started.Task;

    public async Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct)
    {
        await onOutput(new AgentOutput("text", "Summary: logout button"));
        _started.TrySetResult();
        if (Hold) await Task.Delay(Timeout.Infinite, ct);
        return new AgentResult(true, null, 11, 22, request.Role switch
        {
            "review" when request.Prompt.Contains("Review the whole change on the branch", StringComparison.Ordinal) => FinalApproval,
            "review" => Approval,
            "investigate" => ClearInvestigation,
            _ => null,
        });
    }
}

public sealed class FakeDashboardLauncher(string? warning = null) : IDashboardLauncher
{
    public int Calls;

    public Task<string?> EnsureRunningAsync(FactoryConfig config, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(warning);
    }
}

public static class TestPorts
{
    public static int Free()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>A started factory on a free loopback port with a temp state directory; config.json points CLI clients at it.</summary>
public sealed class TestFactory : IAsyncDisposable
{
    private readonly SqliteRunStore _store;

    private TestFactory(string directory, FactoryConfig config, SqliteRunStore store, WebApplication app, HttpClient http)
    {
        Directory = directory;
        Config = config;
        _store = store;
        App = app;
        Http = http;
    }

    public string Directory { get; }
    public FactoryConfig Config { get; }
    public FakeWorkspaceProvider Workspaces { get; private init; } = new();
    public IRunStore Store => _store;
    public WebApplication App { get; }
    public HttpClient Http { get; }

    /// <summary>
    /// True when the factory was started with quietScheduler: a Paused run keeps the scheduler from starting queued runs for
    /// the factory's whole life, and its startup pass has finished.
    /// </summary>
    public bool QuietScheduler { get; private init; }

    public static async Task<TestFactory> StartAsync(IAgentRunner runner, FakeWorkspaceProvider? workspaces = null,
        Dictionary<string, RepoConfig>? repos = null, int maxReplans = 0, ICommandRunner? commands = null,
        Func<IRunStore, IEnumerable<IRunNotifier>>? notifiers = null, bool quietScheduler = false)
    {
        workspaces ??= new FakeWorkspaceProvider();
        commands ??= new FakeCommandRunner();
        var directory = Path.Combine(Path.GetTempPath(), "cfactory-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(directory);
        var config = new FactoryConfig
        {
            ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free(), Repos = repos ?? [], MaxReplans = maxReplans,
        };
        config.Save(ConfigLoader.ConfigPath(directory));

        var store = new SqliteRunStore(Path.Combine(directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        // quietScheduler: a stale Running run that the scheduler's startup pass fails marks that pass as done, and a Paused
        // run keeps the scheduler from starting any queued run until a test takes it with TakeQuietBlocker().
        long staleId = 0, blockerId = 0;
        if (quietScheduler)
        {
            staleId = (await store.AddRunAsync("text", "Startup marker", PbiSnapshot.Create("body"))).Id;
            await store.SetRunStateAsync(staleId, RunState.Running);
            blockerId = (await store.AddRunAsync("text", "Scheduler blocker", PbiSnapshot.Create("body"))).Id;
            await store.SetRunStateAsync(blockerId, RunState.Running);
            await store.PauseRunAsync(blockerId, DateTimeOffset.UtcNow.AddHours(1));
        }
        var app = FactoryApp.Build(config, store, runner, workspaces, commands, notifiers?.Invoke(store) ?? [], Path.Combine(directory, "work"), directory);
        await app.StartAsync();
        if (quietScheduler)
        {
            var marker = await Poll.UntilAsync(async () => (await store.GetRunAsync(staleId))!.State, state => state != RunState.Running, 30);
            if (marker == RunState.Running) throw new TimeoutException("The scheduler did not finish its startup pass.");
        }
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.ApiPort}") };
        return new TestFactory(directory, config, store, app, http) { Workspaces = workspaces, QuietScheduler = quietScheduler };
    }

    public async ValueTask DisposeAsync()
    {
        Http.Dispose();
        await App.StopAsync();
        await App.DisposeAsync();
        await _store.DisposeAsync();
        try
        {
            System.IO.Directory.Delete(Directory, true);
        }
        catch (IOException)
        {
            // A lingering SQLite handle must not fail the test.
        }
    }
}

public static class Poll
{
    public static async Task<T> UntilAsync<T>(Func<Task<T>> read, Func<T, bool> done, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var value = await read();
            if (done(value) || DateTime.UtcNow > deadline) return value;
            await Task.Delay(25);
        }
    }
}
