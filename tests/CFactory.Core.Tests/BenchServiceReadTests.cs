using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class BenchServiceReadTests : IDisposable
{
    private readonly string state = Path.Combine(Path.GetTempPath(), "cfactory-benchread-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryRunStore runs = new();
    private readonly InMemoryBenchStore bench;

    public BenchServiceReadTests()
    {
        Directory.CreateDirectory(state);
        bench = new InMemoryBenchStore(runs);
        foreach (var name in new[] { "alpha", "beta" })
        {
            var dir = Path.Combine(state, "bench", name);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "case.md"), $"---\nrepo: cfactory\nbaseCommit: abc1234\ntitle: T\n---\nText {name}.\n");
        }
    }

    public void Dispose() => Directory.Delete(state, true);

    private static FactoryConfig Config(string state, int maxAttempts = 5) => new()
    {
        Repos = new() { ["cfactory"] = new RepoConfig { Path = Path.Combine(state, "repo") } },
        MaxAttempts = maxAttempts,
    };

    private BenchService Service(FactoryConfig? config = null, Func<long, Task<bool>>? stop = null) =>
        new(bench, config ?? Config(state), new FakeWorkspaceProvider(), state, runs: runs, stopRun: stop);

    [Fact]
    public async Task The_report_shows_the_stored_configuration_after_the_configuration_changed()
    {
        var started = await Service(Config(state, 5)).StartAsync([], 1, "first", CancellationToken.None);

        var report = await Service(Config(state, 9)).GetReportAsync(started.Bench.Id);

        Assert.Equal(5, report!.Config.MaxAttempts);
        Assert.Equal("first", report.Bench.Label);
    }

    [Fact]
    public async Task Items_of_runs_that_ended_without_success_become_failed_and_the_benchmark_finishes()
    {
        var service = Service();
        var started = await service.StartAsync([], 1, null, CancellationToken.None);
        var items = await bench.ListBenchItemsAsync(started.Bench.Id);
        await runs.SetRunStateAsync(items[0].RunId, RunState.Running);
        await runs.SetRunStateAsync(items[0].RunId, RunState.Failed);
        await runs.SetRunStateAsync(items[1].RunId, RunState.Running);
        await runs.SetRunStateAsync(items[1].RunId, RunState.NeedsClarification);

        var report = await service.GetReportAsync(started.Bench.Id);

        Assert.All(report!.Items, i => Assert.Equal(BenchResults.Failed, i.Result));
        Assert.NotNull(report.Bench.FinishedAt);
        Assert.Equal(0, report.Totals.PassAtKCases);
        Assert.Equal(2, report.Totals.FinishedCases);
    }

    [Fact]
    public async Task A_succeeded_run_without_a_grade_stays_open_and_the_benchmark_is_not_finished()
    {
        var service = Service();
        var started = await service.StartAsync(["alpha"], 1, null, CancellationToken.None);
        var item = Assert.Single(await bench.ListBenchItemsAsync(started.Bench.Id));
        await runs.SetRunStateAsync(item.RunId, RunState.Running);
        await runs.SetRunStateAsync(item.RunId, RunState.Succeeded);

        var report = await service.GetReportAsync(started.Bench.Id);

        Assert.Null(Assert.Single(report!.Items).Result);
        Assert.Null(report.Bench.FinishedAt);
        Assert.Equal(1, report.Totals.PendingCases);
        var listed = Assert.Single(await service.ListAsync());
        Assert.Equal((0, 1), (listed.ItemsDone, listed.ItemsTotal));
    }

    [Fact]
    public async Task Stop_stops_only_the_runs_of_the_benchmark_that_are_not_finished()
    {
        var stoppedIds = new List<long>();
        var service = Service(stop: id =>
        {
            stoppedIds.Add(id);
            return Task.FromResult(true);
        });
        var first = await service.StartAsync(["alpha"], 2, null, CancellationToken.None);
        var second = await service.StartAsync(["beta"], 1, null, CancellationToken.None);
        var ordinary = runs.SeedRun("ordinary", "text", RunState.Queued);
        var firstItems = await bench.ListBenchItemsAsync(first.Bench.Id);
        await runs.SetRunStateAsync(firstItems[1].RunId, RunState.Running);
        await runs.SetRunStateAsync(firstItems[1].RunId, RunState.Succeeded);

        var stopped = await service.StopAsync(first.Bench.Id);

        Assert.Equal(1, stopped);
        Assert.Equal([firstItems[0].RunId], stoppedIds);
        Assert.DoesNotContain(ordinary.Id, stoppedIds);
        var secondItem = Assert.Single(await bench.ListBenchItemsAsync(second.Bench.Id));
        Assert.DoesNotContain(secondItem.RunId, stoppedIds);
        Assert.Null(await service.StopAsync(999));
    }

    [Fact]
    public async Task Compare_of_an_unknown_benchmark_is_null()
    {
        var started = await Service().StartAsync(["alpha"], 1, null, CancellationToken.None);
        Assert.Null(await Service().CompareAsync(started.Bench.Id, 999));
        Assert.Null(await Service().CompareAsync(999, started.Bench.Id));
        Assert.Null(await Service().GetReportAsync(999));
    }
}
