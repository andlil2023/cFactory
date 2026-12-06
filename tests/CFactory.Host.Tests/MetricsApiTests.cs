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
        return await factory.SeedRunAsync(final, "text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path,
            failureReason: final == RunState.Failed ? "boom" : null);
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
        var run = await factory.SeedRunAsync(RunState.ReviewFailed, "text", "T", PbiSnapshot.Create("b"), failureReason: "review failed");

        var card = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard");
        Assert.Equal("open", card!.Outcome);
    }

    [Fact]
    public async Task Scorecard_of_a_finished_run_has_its_outcome_and_unknown_cost()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await factory.SeedRunAsync(RunState.Succeeded, "text", "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path);
        var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m");
        await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 10, 5, null);

        var card = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard");
        Assert.Equal("succeeded", card!.Outcome);
        Assert.Equal(run.Id, card.RunId);
        Assert.Null(card.TotalUsage.Cost);
    }

    [Fact]
    public async Task Scorecard_and_metrics_show_the_pull_request_outcome()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var run = await FinishedRunAsync(factory, RunState.Succeeded);
        var bare = await FinishedRunAsync(factory, RunState.Succeeded);
        var created = new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.Zero);
        await factory.Store.UpsertPrOutcomeAsync(new PrOutcome(run.Id, "completed", created, created.AddHours(4), false, 2, 7, 3, 99, true,
            created.AddDays(40)));

        var card = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{run.Id}/scorecard");
        Assert.Equal("completed", card!.PrStatus);
        Assert.Equal(false, card.MergedAsIs);
        Assert.Equal(2, card.HumanCommits);
        Assert.Equal(7, card.HumanLinesAdded);
        Assert.Equal(3, card.HumanLinesRemoved);
        Assert.Equal(99, card.RevertPrId);
        Assert.NotNull(card.TimeToMergeSeconds);

        var none = await factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{bare.Id}/scorecard");
        Assert.Null(none!.PrStatus);
        Assert.Null(none.TimeToMergeSeconds);
        Assert.Null(none.HumanLinesAdded);
        Assert.Null(none.HumanLinesRemoved);

        var metrics = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics");
        Assert.Equal(1, metrics!.Total.PrCompleted);
        Assert.Equal(1.0, metrics.Total.PrYield!.Value);
        Assert.Equal(0.0, metrics.Total.MergedAsIsRate!.Value);
        Assert.Equal(4 * 3600, metrics.Total.TimeToMergeMedianSeconds!.Value);
        Assert.Equal(1.0, metrics.Total.PossibleRevertRate!.Value);
    }

    [Fact]
    public void Formatter_prints_the_pull_request_figures_in_week_rows()
    {
        var unknown = new FigureDto(null, 0, 0);
        var figures = new MetricsFiguresDto(2, 2, 0, 0, 0, unknown, unknown, unknown, unknown, unknown, unknown, unknown, unknown,
            unknown, unknown, [], 3, 1, 2, new FigureDto(0.75, 4, 0), new FigureDto(0.5, 3, 0), new FigureDto(0.1, 3, 0),
            new FigureDto(3600, 3, 0), new FigureDto(7200, 3, 0), new FigureDto(0.25, 4, 0));
        var writer = new StringWriter();
        MetricsFormatter.Write(writer, new MetricsDto(new MetricsQuery(), figures, [new WeekMetricsDto(2026, 48, "2026-W48", figures)]));
        var row = writer.ToString().Split('\n').Single(l => l.StartsWith("2026-W48"));

        Assert.Contains("75%", row);
        Assert.Contains("50%", row);
        Assert.Contains("1h 00m", row);
        Assert.Contains("25%", row);
    }

    [Fact]
    public void Formatter_prints_the_pull_request_figures()
    {
        var unknown = new FigureDto(null, 0, 0);
        var figures = new MetricsFiguresDto(2, 2, 0, 0, 0, unknown, unknown, unknown, unknown, unknown, unknown, unknown, unknown,
            unknown, unknown, [], 3, 1, 2, new FigureDto(0.75, 4, 0), new FigureDto(0.5, 3, 0), new FigureDto(0.1, 3, 0),
            new FigureDto(3600, 3, 0), new FigureDto(7200, 3, 0), new FigureDto(0.25, 4, 0));
        var writer = new StringWriter();
        MetricsFormatter.Write(writer, new MetricsDto(new MetricsQuery(), figures, []));
        var text = writer.ToString();

        Assert.Contains("Pull requests: completed 3, abandoned 1, active 2", text);
        Assert.Contains("Pull request yield: 75% (based on 4 runs, 0 left out)", text);
        Assert.Contains("Merged-as-is rate: 50%", text);
        Assert.Contains("Time to merge median: 1h 00m", text);
        Assert.Contains("Possible revert rate: 25%", text);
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
    public async Task Cli_metrics_prints_api_figures_with_explicit_bounds_and_without_a_date_default()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos);
        var succeeded = await FinishedRunAsync(factory, RunState.Succeeded);
        await ReliabilityReportTests.SetFinishAsync(factory, succeeded.Id, new DateTimeOffset(2010, 1, 11, 0, 0, 0, TimeSpan.Zero));
        await FinishedRunAsync(factory, RunState.Failed);

        var stdout = new StringWriter();
        var context = new CliContext(factory.Directory, stdout, new StringWriter(), new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new FakeCommandRunner() };
        await CompareAsync(["metrics", "--repo", "cfactory"], "/api/metrics?repo=cfactory", 2);
        await CompareAsync(["metrics", "--repo", "cfactory", "--since", "2010-01-11", "--until", "2010-01-11"],
            "/api/metrics?repo=cfactory&since=2010-01-11&until=2010-01-11", 1);

        async Task CompareAsync(string[] args, string path, int expectedRuns)
        {
            stdout.GetStringBuilder().Clear();
            Assert.Equal(0, await Commands.RunAsync(args, context));
            var dto = await factory.Http.GetFromJsonAsync<MetricsDto>(path);
            Assert.Equal(expectedRuns, dto!.Total.Runs);
            var expected = new StringWriter();
            MetricsFormatter.Write(expected, dto);
            Assert.Equal(expected.ToString().ReplaceLineEndings(), stdout.ToString().ReplaceLineEndings());
            Assert.Contains($"Runs: {expectedRuns} ", stdout.ToString());
        }
    }

    [Fact]
    public async Task Include_bench_parameter_is_read_by_the_api_and_sent_by_the_cli()
    {
        // CreateBenchAsync queues its runs, so the scheduler stays off.
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        await FinishedRunAsync(factory, RunState.Succeeded);
        await ((IBenchStore)factory.Store).CreateBenchAsync(null, 1, "{}",
            [new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("b"), "cfactory", Repos["cfactory"].Path, "abc1234")]);
        var benchRun = (await factory.Store.ListRunsAsync()).Single(r => r.BenchId is not null);
        await factory.Store.SetRunStateAsync(benchRun.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(benchRun.Id, RunState.Succeeded);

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

    [Theory]
    [InlineData("/api/metrics?repo=&model=&since=&until=")]
    [InlineData("/api/metrics?since=%20&until=%20")]
    public async Task Legacy_metrics_treat_blank_bounds_as_omitted(string path)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, startScheduler: false);
        var run = await FinishedRunAsync(factory, RunState.Succeeded);
        await ReliabilityReportTests.SetFinishAsync(factory, run.Id, new DateTimeOffset(2010, 1, 11, 0, 0, 0, TimeSpan.Zero));

        using var unfiltered = await factory.Http.GetAsync("/api/metrics");
        using var blankBounds = await factory.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, unfiltered.StatusCode);
        Assert.Equal(HttpStatusCode.OK, blankBounds.StatusCode);
        Assert.Equal(1, (await unfiltered.Content.ReadFromJsonAsync<MetricsDto>())!.Total.Runs);
        Assert.Equal(await unfiltered.Content.ReadAsStringAsync(), await blankBounds.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("since=yesterday")]
    [InlineData("until=2024-02-30")]
    [InlineData("since=2021-01-02&until=2021-01-01")]
    public async Task Metrics_endpoints_reject_malformed_or_reversed_dates(string filter)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        using var legacy = await factory.Http.GetAsync($"/api/metrics?{filter}");
        using var reliability = await factory.Http.GetAsync($"/api/metrics/reliability?{filter}");
        Assert.Equal(HttpStatusCode.BadRequest, legacy.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, reliability.StatusCode);
    }

    [Theory]
    [InlineData("since=")]
    [InlineData("until=")]
    public async Task Reliability_endpoint_rejects_explicit_blank_bounds(string filter)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        using var response = await factory.Http.GetAsync($"/api/metrics/reliability?{filter}");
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
