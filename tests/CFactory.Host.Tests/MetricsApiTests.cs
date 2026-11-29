using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public class MetricsApiTests
{
    private static readonly Dictionary<string, RepoConfig> Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\repos\cfactory" } };

    private static async Task<Run> FinishedRunAsync(TestFactory factory, RunState final)
    {
        using var seed = await factory.BeginSeedAsync();
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(run.Id, final, final == RunState.Failed ? "boom" : null);
        return run;
    }

    [Fact]
    public async Task Scorecard_of_an_unknown_run_is_404()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/runs/999/scorecard");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Scorecard_of_an_unfinished_run_has_outcome_open()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        await factory.StopSchedulerAsync();
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(run.Id, RunState.ReviewFailed, "review failed");

        var card = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard");
        Assert.Equal("open", card!.Outcome);
    }

    [Fact]
    public async Task Scorecard_of_a_finished_run_has_its_outcome_and_unknown_cost()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, inspectionOnly: true);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
        var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m");
        await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 10, 5, null);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Succeeded);

        var card = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard");
        Assert.Equal("succeeded", card!.Outcome);
        Assert.Equal(run.Id, card.RunId);
        Assert.Null(card.TotalUsage.Cost);
    }

    [Fact]
    public async Task Metrics_count_finished_repository_runs_and_apply_the_repo_filter()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        await FinishedRunAsync(factory, RunState.Succeeded);
        await FinishedRunAsync(factory, RunState.Failed);

        var all = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics");
        Assert.Equal(2, all!.Total.Runs);
        Assert.Equal(1, all.Total.Succeeded);
        Assert.Equal(1, all.Total.Failed);

        var other = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics?repo=nothing");
        Assert.Equal(0, other!.Total.Runs);

        var same = await MetricsMapper.GetMetricsAsync(factory.Store, new MetricsQuery());
        Assert.Equal(all.Total, same.Total, MetricsComparer.Instance);
    }

    [Fact]
    public async Task Cli_metrics_prints_the_figures_of_the_api_dto_for_the_same_filter()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        await FinishedRunAsync(factory, RunState.Succeeded);
        await FinishedRunAsync(factory, RunState.Failed);

        var stdout = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, new StringWriter(), new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new FakeCommandRunner() };
        var exit = await Commands.RunAsync(
            ["metrics", "--repo", "cfactory", "--since", "2000-01-01", "--until", "2100-01-01"], context);
        Assert.Equal(0, exit);

        var dto = await factory.Http.GetFromJsonAsync<MetricsDto>(
            "/api/metrics?repo=cfactory&since=2000-01-01&until=2100-01-01");
        var expected = new StringWriter();
        MetricsFormatter.Write(expected, dto!);
        Assert.Equal(expected.ToString().ReplaceLineEndings(), stdout.ToString().ReplaceLineEndings());
        Assert.Contains("Runs: 2 (succeeded 1, failed 1", stdout.ToString());
    }

    [Fact]
    public async Task Include_bench_parameter_is_read_by_the_api_and_sent_by_the_cli()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        await FinishedRunAsync(factory, RunState.Succeeded);
        await factory.StopSchedulerAsync();
        await ((IBenchStore)factory.Store).CreateBenchAsync(null, 1, "{}",
            [new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path, "abc1234")]);
        var benchRun = (await factory.Store.ListRunsAsync()).Single(r => r.BenchId is not null);
        await factory.Store.SetRunStateAsync(benchRun.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(benchRun.Id, RunState.Succeeded);
        Assert.Equal(RunState.Succeeded, (await factory.Store.GetRunAsync(benchRun.Id))!.State);
        Assert.Empty(await factory.Store.ListExecutionsAsync(benchRun.Id));

        var off = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics");
        Assert.False(off!.Query.IncludeBench);
        Assert.Equal(1, off.Total.Runs);
        var on = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics?includeBench=true");
        Assert.True(on!.Query.IncludeBench);
        Assert.Equal(2, on.Total.Runs);

        string Run(params string[] args)
        {
            var stdout = new StringWriter();
            var context = new CliContext(factory.Directory, stdout, new StringWriter(), new FakeDashboardLauncher(),
                _ => new FakeAgentRunner(), _ => new FakeWorkspaceProvider(), TimeProvider.System)
                { CreateCommandRunner = _ => new FakeCommandRunner() };
            Assert.Equal(0, Commands.RunAsync(args, context).GetAwaiter().GetResult());
            return stdout.ToString();
        }
        Assert.Contains("Runs: 1 ", Run("metrics"));
        Assert.Contains("Runs: 2 ", Run("metrics", "--include-bench"));
    }

    [Fact]
    public async Task Metrics_with_a_bad_date_is_400()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var response = await factory.Http.GetAsync("/api/metrics?since=yesterday");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public void Formatter_shows_dash_left_out_count_and_notional_cost_label()
    {
        var unknown = new FigureDto(null, 0, 2);
        var known = new FigureDto(0.5, 2, 0);
        var figures = new MetricsFiguresDto(2, 1, 1, 0, 0, known, known, known, known, known, unknown, unknown, unknown,
            unknown, unknown, []);
        var dto = new MetricsDto(new MetricsQuery("cfactory"), figures, [new WeekMetricsDto(2026, 48, "2026-W48", figures)]);

        var writer = new StringWriter();
        MetricsFormatter.Write(writer, dto);
        var text = writer.ToString();

        Assert.Contains("Notional cost per succeeded run: - (based on 0 runs, 2 left out)", text);
        Assert.Contains("Success rate: 50% (based on 2 runs, 0 left out)", text);
        Assert.Contains("2026-W48", text);
        Assert.Contains("repo cfactory", text);
    }

    private sealed class MetricsComparer : IEqualityComparer<MetricsFiguresDto>
    {
        public static readonly MetricsComparer Instance = new();
        public bool Equals(MetricsFiguresDto? x, MetricsFiguresDto? y) =>
            x is not null && y is not null && x.Runs == y.Runs && x.Succeeded == y.Succeeded && x.Failed == y.Failed
            && x.SuccessRate == y.SuccessRate && x.CostPerSucceededRun == y.CostPerSucceededRun;
        public int GetHashCode(MetricsFiguresDto obj) => obj.Runs;
    }
}
