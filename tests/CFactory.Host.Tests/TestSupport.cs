using System.Net;
using System.Net.Sockets;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Host;
using CFactory.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
    // Hold the endpoint without listening: connect must be refused and another
    // process (or an outgoing client socket) cannot claim the port mid-test.
    public static Socket ReserveRefused(out int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            port = ((IPEndPoint)socket.LocalEndPoint!).Port;
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static int Free()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// A started factory on a free loopback port with a temp state directory; config.json points CLI clients at it.
/// Seeded runs must not be visible to a live scheduler: it starts a Queued run, and its start-up pass fails runs that
/// are Running. So a test seeds with <see cref="SeedRunAsync"/> (one transaction, straight into the target state) or
/// starts the factory with startScheduler: false. Only tests that mean the scheduler to run a run leave it on.
/// </summary>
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
    public FakeWorkspaceProvider Workspaces => (FakeWorkspaceProvider)App.Services.GetRequiredService<IWorkspaceProvider>();
    public IRunStore Store => _store;
    public WebApplication App { get; }
    public HttpClient Http { get; }

    public static async Task<TestFactory> StartAsync(IAgentRunner runner, IWorkspaceProvider? workspaces = null,
        Dictionary<string, RepoConfig>? repos = null, int maxReplans = 0, ICommandRunner? commands = null,
        Func<IRunStore, IEnumerable<IRunNotifier>>? notifiers = null, bool startScheduler = true)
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
        var app = FactoryApp.Build(config, store, runner, workspaces, commands, notifiers?.Invoke(store) ?? [], Path.Combine(directory, "work"), directory);
        await app.StartAsync();
        if (!startScheduler)
        {
            // The store is still empty, so the loop's start-up pass did nothing; stop it and wait for it to end.
            var service = app.Services.GetServices<IHostedService>().First(s => s.GetType().DeclaringType == typeof(FactoryApp));
            await service.StopAsync(CancellationToken.None);
        }
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.ApiPort}") };
        return new TestFactory(directory, config, store, app, http);
    }

    /// <summary>
    /// Writes a run straight into its target state in one transaction, so it is never visible as Queued or Running.
    /// Tasks, executions and reviews are added afterwards through the store, which does not change the run state.
    /// </summary>
    public async Task<Run> SeedRunAsync(RunState state, string source = "text", string title = "T", PbiSnapshot? snapshot = null,
        string? repo = null, string? repoPath = null, string? branch = null, string? worktreePath = null,
        string? failureReason = null, DateTimeOffset? resumeAt = null, long? proceedsFrom = null)
    {
        snapshot ??= PbiSnapshot.Create("body");
        var now = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        var started = state == RunState.Queued ? null : now;
        var finished = state is RunState.Succeeded or RunState.Failed or RunState.Stopped or RunState.NeedsClarification ? now : null;
        var resume = state == RunState.Paused
            ? (resumeAt ?? DateTimeOffset.UtcNow.AddHours(1)).ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture)
            : null;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Directory, "factory.db"), Pooling = false, DefaultTimeout = 30,
        }.ToString();
        await using var conn = new SqliteConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
        long id;
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText =
                """
                INSERT INTO runs (source, title, snapshot_text, snapshot_sha256, state, created_at, started_at, finished_at,
                                  failure_reason, repo, repo_path, branch, worktree_path, proceeds_from, resume_at, metrics_recorded)
                VALUES ($source, $title, $text, $sha, $state, $now, $started, $finished,
                        $reason, $repo, $repoPath, $branch, $worktree, $proceedsFrom, $resume, 1)
                RETURNING id
                """;
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$text", snapshot.Text);
            cmd.Parameters.AddWithValue("$sha", snapshot.Sha256);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$started", (object?)started ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$finished", (object?)finished ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$reason", (object?)failureReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$repo", (object?)repo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$repoPath", (object?)repoPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$branch", (object?)branch ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$worktree", (object?)worktreePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proceedsFrom", (object?)proceedsFrom ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$resume", (object?)resume ?? DBNull.Value);
            id = (long)(await cmd.ExecuteScalarAsync())!;
        }
        if (state == RunState.Paused)
        {
            await using var pause = conn.CreateCommand();
            pause.Transaction = tx;
            pause.CommandText =
                "INSERT INTO run_pauses (run_id, paused_at, resumed_at, reason) VALUES ($id, $now, NULL, 'usage limit')";
            pause.Parameters.AddWithValue("$id", id);
            pause.Parameters.AddWithValue("$now", now);
            await pause.ExecuteNonQueryAsync();
        }
        await tx.CommitAsync();
        return (await Store.GetRunAsync(id))!;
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
            if (done(value)) return value;
            // Fail loudly: returning the last value on timeout let a test pass without its condition ever being met.
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Condition not met within {seconds}s; last value: {value}");
            await Task.Delay(25);
        }
    }
}
