using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Storage.Tests;

public sealed class BenchStorageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-bench-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
    private SqliteRunStore? _store;

    private async Task<SqliteRunStore> OpenAsync()
    {
        _store = new SqliteRunStore(Path.Combine(_dir, "state.db"), _time);
        await _store.InitializeAsync();
        return _store;
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static BenchRunSpec Spec(string name, int iteration) =>
        new(name, iteration, "Title " + name, PbiSnapshot.Create("text " + name), "cfactory", "/repo", "abc123");

    [Fact]
    public async Task A_benchmark_with_its_runs_and_items_round_trips()
    {
        var store = await OpenAsync();
        IBenchStore bench = store;

        var created = await bench.CreateBenchAsync("first", 2, "{\"a\":1}",
            [Spec("one", 1), Spec("one", 2), Spec("two", 1), Spec("two", 2)]);

        Assert.Equal("first", created.Label);
        Assert.Equal(2, created.K);
        Assert.Equal("{\"a\":1}", created.ConfigJson);
        Assert.Null(created.FinishedAt);
        Assert.Equal(created, await bench.GetBenchAsync(created.Id));
        Assert.Single(await bench.ListBenchesAsync());
        Assert.Null(await bench.GetBenchAsync(99));

        var runs = await store.ListRunsAsync();
        Assert.Equal(4, runs.Count);
        Assert.All(runs, r =>
        {
            Assert.Equal(RunState.Queued, r.State);
            Assert.Equal(created.Id, r.BenchId);
            Assert.Equal("abc123", r.BaseCommit);
            Assert.Equal("cfactory", r.Repo);
        });
        Assert.Equal(["bench:one#1", "bench:one#2", "bench:two#1", "bench:two#2"], runs.Select(r => r.Source));

        var items = await bench.ListBenchItemsAsync(created.Id);
        Assert.Equal(4, items.Count);
        Assert.All(items, i => Assert.Null(i.Result));
        Assert.Equal(runs.Select(r => r.Id).Order(), items.Select(i => i.RunId).Order());

        await bench.SetBenchItemResultAsync(created.Id, "one", 2, BenchResults.Passed, "[{\"name\":\"t\"}]");
        var updated = (await bench.ListBenchItemsAsync(created.Id)).Single(i => i.CaseName == "one" && i.Iteration == 2);
        Assert.Equal("passed", updated.Result);
        Assert.Equal("[{\"name\":\"t\"}]", updated.GradeJson);
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            bench.SetBenchItemResultAsync(created.Id, "none", 1, BenchResults.Failed, null));

        _time.Advance(TimeSpan.FromMinutes(5));
        await bench.SetBenchFinishedAsync(created.Id);
        Assert.Equal(_time.GetUtcNow(), (await bench.GetBenchAsync(created.Id))!.FinishedAt);
    }

    [Fact]
    public async Task Pi_benchmark_runs_and_agent_executions_carry_provenance()
    {
        var store = await OpenAsync();
        var b = await store.CreateBenchAsync(null, 1, "{}",
            [Spec("one", 1) with { AgentBackend = AgentBackends.Pi }]);
        var run = await store.GetRunAsync(Assert.Single(await store.ListBenchItemsAsync(b.Id)).RunId);
        Assert.Equal(AgentBackends.Pi, run!.AgentBackend);
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "gpt-example");
        Assert.Equal(AgentBackends.Pi, execution.AgentBackend);
        Assert.Equal(AgentBackends.OpenAi, execution.Provider);
        var factory = await store.AddExecutionAsync(run.Id, "retry", "factory", "");
        Assert.Null(factory.AgentBackend);
        Assert.Null(factory.Provider);
    }

    [Fact]
    public async Task Pi_execution_preserves_qualified_model_and_actual_provider()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("x"), agentBackend: AgentBackends.Pi);
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "local-demo/qwen");
        Assert.Equal("local-demo", execution.Provider);
        Assert.Equal("local-demo/qwen", execution.Model);
    }

    [Fact]
    public async Task Ordinary_runs_have_no_bench_and_a_failed_create_leaves_nothing()
    {
        var store = await OpenAsync();
        IBenchStore bench = store;
        var plain = await store.AddRunAsync("text", "t", PbiSnapshot.Create("x"));
        Assert.Null(plain.BenchId);
        Assert.Null(plain.BaseCommit);

        // The same case and iteration twice violates the primary key; the transaction must roll back.
        await Assert.ThrowsAnyAsync<Exception>(() => bench.CreateBenchAsync(null, 1, "{}", [Spec("one", 1), Spec("one", 1)]));

        Assert.Empty(await bench.ListBenchesAsync());
        Assert.Single(await store.ListRunsAsync());
    }
}
