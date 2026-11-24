using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Storage.Tests;

public sealed class SqliteRunStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private readonly List<SqliteRunStore> _stores = [];

    private string DbPath => Path.Combine(_dir, "sub", "factory.db");

    private async Task<SqliteRunStore> OpenAsync()
    {
        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await store.InitializeAsync();
        return store;
    }

    public void Dispose()
    {
        foreach (var s in _stores) s.DisposeAsync().AsTask().GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task AddRun_returns_queued_run_with_snapshot()
    {
        var store = await OpenAsync();
        var snap = PbiSnapshot.Create("body");
        var run = await store.AddRunAsync("pbi:42", "Title", snap);

        Assert.Equal(RunState.Queued, run.State);
        Assert.True(run.Id > 0);
        Assert.Equal(_time.GetUtcNow(), run.CreatedAt);

        var loaded = await store.GetRunAsync(run.Id);
        Assert.NotNull(loaded);
        Assert.Equal("pbi:42", loaded.Source);
        Assert.Equal("Title", loaded.Title);
        Assert.Equal(snap, loaded.Snapshot);
        Assert.True(loaded.Snapshot.IsIntact());
        Assert.Null(await store.GetRunAsync(9999));
    }

    [Fact]
    public async Task Snapshot_roundtrips_special_text()
    {
        var store = await OpenAsync();
        foreach (var text in new[] { "<div>Åtgärd \"x\"</div>\r\n\tline2", new string('x', 100_000) })
        {
            var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create(text));
            var loaded = await store.GetRunAsync(run.Id);
            Assert.Equal(text, loaded!.Snapshot.Text, StringComparer.Ordinal);
            Assert.True(loaded.Snapshot.IsIntact());
        }
    }

    [Fact]
    public async Task SetRunState_sets_timestamps()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));

        var started = _time.GetUtcNow();
        var running = await store.SetRunStateAsync(run.Id, RunState.Running);
        Assert.Equal(RunState.Running, running.State);
        Assert.Equal(started, running.StartedAt);
        Assert.Null(running.FinishedAt);

        _time.Advance(TimeSpan.FromMinutes(5));
        var done = await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(started, done.StartedAt);
        Assert.Equal(_time.GetUtcNow(), done.FinishedAt);

        var run2 = await store.AddRunAsync("text", "t2", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run2.Id, RunState.Running);
        var failed = await store.SetRunStateAsync(run2.Id, RunState.Failed, "boom");
        Assert.Equal(RunState.Failed, failed.State);
        Assert.Equal("boom", failed.FailureReason);
        Assert.NotNull(failed.FinishedAt);
    }

    [Fact]
    public async Task SetRunState_rejects_illegal_transition()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetRunStateAsync(run.Id, RunState.Running));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.SetRunStateAsync(9999, RunState.Running));
    }

    [Fact]
    public async Task ListRuns_is_oldest_first()
    {
        var store = await OpenAsync();
        var a = await store.AddRunAsync("text", "a", PbiSnapshot.Create("a"));
        _time.Advance(TimeSpan.FromSeconds(1));
        var b = await store.AddRunAsync("text", "b", PbiSnapshot.Create("b"));
        _time.Advance(TimeSpan.FromSeconds(1));
        var c = await store.AddRunAsync("text", "c", PbiSnapshot.Create("c"));

        var list = await store.ListRunsAsync();
        Assert.Equal([a.Id, b.Id, c.Id], list.Select(r => r.Id));
    }

    [Fact]
    public async Task Execution_lifecycle()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        var exec = await store.AddExecutionAsync(run.Id, "plan", "planner", "opus");
        Assert.Equal(ExecutionState.Running, exec.State);
        Assert.Equal(run.Id, exec.RunId);
        Assert.Equal(_time.GetUtcNow(), exec.StartedAt);

        _time.Advance(TimeSpan.FromSeconds(30));
        var fin = await store.FinishExecutionAsync(exec.Id, ExecutionState.Succeeded, 10, 20, null);
        Assert.Equal(ExecutionState.Succeeded, fin.State);
        Assert.Equal(10, fin.InputTokens);
        Assert.Equal(20, fin.OutputTokens);
        Assert.Equal(_time.GetUtcNow(), fin.FinishedAt);
        Assert.Null(fin.Error);

        var list = await store.ListExecutionsAsync(run.Id);
        Assert.Equal(fin, Assert.Single(list));
    }

    [Fact]
    public async Task AppendOutput_assigns_increasing_seq_per_execution()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        var e1 = await store.AddExecutionAsync(run.Id, "s", "r", "m");
        var e2 = await store.AddExecutionAsync(run.Id, "s2", "r", "m");

        var seqs = new List<int>();
        foreach (var t in new[] { "a", "b", "c" })
            seqs.Add((await store.AppendOutputAsync(e1.Id, "text", t)).Seq);
        Assert.Equal([1, 2, 3], seqs);
        Assert.Equal(1, (await store.AppendOutputAsync(e2.Id, "text", "x")).Seq);

        var listed = await store.ListOutputAsync(e1.Id);
        Assert.Equal(["a", "b", "c"], listed.Select(o => o.Text));
    }

    [Fact]
    public async Task FailInterruptedRuns_only_touches_running()
    {
        var store = await OpenAsync();
        var queued = await store.AddRunAsync("text", "q", PbiSnapshot.Create("q"));
        var running = await store.AddRunAsync("text", "r", PbiSnapshot.Create("r"));
        var done = await store.AddRunAsync("text", "d", PbiSnapshot.Create("d"));
        await store.SetRunStateAsync(running.Id, RunState.Running);
        await store.SetRunStateAsync(done.Id, RunState.Running);
        await store.SetRunStateAsync(done.Id, RunState.Succeeded);
        await store.AddExecutionAsync(running.Id, "s", "r", "m");
        var doneExec = await store.AddExecutionAsync(done.Id, "s", "r", "m");
        await store.FinishExecutionAsync(doneExec.Id, ExecutionState.Succeeded, 1, 2, null);

        var n = await store.FailInterruptedRunsAsync("restart");

        Assert.Equal(1, n);
        var r = (await store.GetRunAsync(running.Id))!;
        Assert.Equal(RunState.Failed, r.State);
        Assert.Equal("restart", r.FailureReason);
        Assert.NotNull(r.FinishedAt);
        Assert.Equal(ExecutionState.Failed, (await store.ListExecutionsAsync(running.Id)).Single().State);
        Assert.Equal(ExecutionState.Succeeded, (await store.ListExecutionsAsync(done.Id)).Single().State);
        Assert.Equal(RunState.Queued, (await store.GetRunAsync(queued.Id))!.State);
        Assert.Equal(RunState.Succeeded, (await store.GetRunAsync(done.Id))!.State);
    }

    [Fact]
    public async Task Data_survives_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("pbi:1", "keep", PbiSnapshot.Create("kept"));
        await store.DisposeAsync();
        SqliteConnection.ClearAllPools();

        var again = await OpenAsync();
        var loaded = await again.GetRunAsync(run.Id);
        Assert.Equal("keep", loaded!.Title);
        Assert.Equal("kept", loaded.Snapshot.Text);
    }
}
