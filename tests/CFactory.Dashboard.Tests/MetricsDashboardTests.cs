using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Dashboard.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class MetricsDashboardTests : BunitContext
{
    private static FigureDto Unknown(int leftOut = 0) => new(null, 0, leftOut);

    private static MetricsFiguresDto Figures(FigureDto? cost = null) => new(
        3, 2, 1, 0, 0,
        new FigureDto(0.67, 3, 0), new FigureDto(0.5, 4, 0), new FigureDto(1.5, 4, 0),
        new FigureDto(1, 3, 0), new FigureDto(0.5, 2, 0),
        cost ?? new FigureDto(2.5, 2, 0), Unknown(), Unknown(),
        new FigureDto(60, 2, 0), new FigureDto(90, 2, 0),
        [new CauseCountDto("review", 2)]);

    private static ScorecardDto Scorecard(decimal? cost) => new(
        7, "succeeded", 2, 2, 0, 0.5, 1.5,
        new Dictionary<string, int> { ["review"] = 1 },
        1, [new ReviewerFinalDto("a", "Approved")],
        new Dictionary<string, int>(), false, null, 3, 10, 2,
        [new RoleUsageDto("implement", 100, 10, 5, 50, cost)], new RoleUsageDto("total", 100, 10, 5, 50, cost),
        600, 0, 600, 12);

    private sealed class FakeMetrics(MetricsDto? metrics = null, ScorecardDto? scorecard = null) : IMetricsSource
    {
        public List<MetricsQuery> Queries { get; } = [];
        public Task<ScorecardDto?> GetScorecardAsync(long runId) => Task.FromResult(scorecard);
        public Task<MetricsDto?> GetMetricsAsync(MetricsQuery query)
        {
            Queries.Add(query);
            return Task.FromResult(metrics);
        }
    }

    [Fact]
    public void Scorecard_block_shows_unknown_cost_as_dash_and_the_notional_label()
    {
        var cut = Render<ScorecardBlock>(p => p.Add(c => c.Scorecard, Scorecard(null)));

        Assert.Contains("Notional cost", cut.Markup);
        Assert.Equal("-", cut.Find("td.sc-cost").TextContent);
        Assert.Equal("50", cut.Find("td.sc-fpy").TextContent.Replace("%", "").Trim());
    }

    [Fact]
    public void Scorecard_block_shows_dashes_without_an_outcome()
    {
        var cut = Render<ScorecardBlock>(p => p.Add(c => c.Scorecard, Scorecard(1m)));

        foreach (var cls in new[] { "sc-pr-status", "sc-pr-merge", "sc-pr-asis", "sc-pr-commits", "sc-pr-lines", "sc-pr-revert" })
            Assert.Equal("-", cut.Find("td." + cls).TextContent);
    }

    [Fact]
    public void Scorecard_block_shows_the_pull_request_and_marks_the_revert_possible()
    {
        var card = Scorecard(1m) with
        {
            PrStatus = "completed", TimeToMergeSeconds = 3600, MergedAsIs = false, HumanCommits = 2,
            HumanLinesAdded = 7, HumanLinesRemoved = 3, RevertPrId = 99,
        };
        var cut = Render<ScorecardBlock>(p => p.Add(c => c.Scorecard, card));

        Assert.Equal("completed", cut.Find("td.sc-pr-status").TextContent);
        Assert.Equal("1h 0m", cut.Find("td.sc-pr-merge").TextContent);
        Assert.Equal("no", cut.Find("td.sc-pr-asis").TextContent);
        Assert.Equal("2", cut.Find("td.sc-pr-commits").TextContent);
        Assert.Equal("+7 / -3", cut.Find("td.sc-pr-lines").TextContent);
        Assert.Contains("possible", cut.Find("td.sc-pr-revert").TextContent);
        Assert.Contains("99", cut.Find("td.sc-pr-revert").TextContent);
    }

    [Fact]
    public void Metrics_page_shows_the_pull_request_figures()
    {
        var figures = Figures() with
        {
            PrCompleted = 3, PrAbandoned = 1, PrActive = 2, PrYield = new FigureDto(0.75, 4, 0),
            MergedAsIsRate = new FigureDto(0.5, 2, 0), PossibleRevertRate = new FigureDto(0.25, 4, 0),
        };
        var dto = new MetricsDto(new MetricsQuery(), figures, []);
        Services.AddSingleton<IMetricsSource>(new FakeMetrics(dto));

        var cut = Render<Metrics>();
        var text = cut.Find("table.totals-table").TextContent;
        Assert.Contains("Pull request yield", text);
        Assert.Contains("75", text);
        Assert.Contains("3 / 1 / 2", text);
        Assert.Contains("Possible revert rate", text);
        Assert.Contains("Time to merge median", text);
    }

    [Fact]
    public void Metrics_page_shows_the_pull_request_figures_per_week()
    {
        var figures = Figures() with
        {
            PrYield = new FigureDto(0.75, 4, 0), MergedAsIsRate = new FigureDto(0.5, 2, 0),
            TimeToMergeMedianSeconds = new FigureDto(3600, 2, 0), PossibleRevertRate = new FigureDto(0.25, 4, 0),
        };
        var weeks = new[] { new WeekMetricsDto(2026, 48, "2026-W48", figures) };
        Services.AddSingleton<IMetricsSource>(new FakeMetrics(new MetricsDto(new MetricsQuery(), figures, weeks)));

        var cut = Render<Metrics>();
        var row = cut.Find("table.weeks-table tbody tr");

        Assert.Contains("75", row.QuerySelector("td.pr-yield")!.TextContent);
        Assert.Contains("50", row.QuerySelector("td.pr-as-is")!.TextContent);
        Assert.Contains("1h", row.QuerySelector("td.pr-ttm")!.TextContent);
        Assert.Contains("25", row.QuerySelector("td.pr-revert")!.TextContent);
    }

    [Fact]
    public void Scorecard_block_shows_known_cost()
    {
        var cut = Render<ScorecardBlock>(p => p.Add(c => c.Scorecard, Scorecard(1.5m)));

        Assert.Equal("$1.50", cut.Find("td.sc-cost").TextContent);
    }

    [Fact]
    public void Metrics_page_shows_dash_and_left_out_counts()
    {
        var weeks = new[] { new WeekMetricsDto(2026, 48, "2026-W48", Figures(Unknown(2))) };
        var source = new FakeMetrics(new MetricsDto(new MetricsQuery(), Figures(Unknown(2)), weeks));
        Services.AddSingleton<IMetricsSource>(source);

        var cut = Render<Metrics>();

        Assert.Contains("2 left out", cut.Find("table.totals-table").TextContent);
        Assert.Contains("Notional cost per succeeded run", cut.Markup);
        Assert.Contains("2026-W48", cut.Find("table.weeks-table").TextContent);
        var costRow = cut.FindAll("table.totals-table tr")
            .Single(r => r.QuerySelector("td")?.TextContent == "Notional cost per succeeded run");
        Assert.Equal("-", costRow.QuerySelectorAll("td")[1].TextContent);
        var weekRow = cut.FindAll("table.weeks-table tbody tr").Single();
        Assert.StartsWith("-", weekRow.QuerySelectorAll("td")[6].TextContent);
        Assert.Contains("(2 unknown)", weekRow.QuerySelectorAll("td")[6].TextContent);
    }

    [Fact]
    public void Metrics_page_passes_the_filters_on()
    {
        var source = new FakeMetrics(new MetricsDto(new MetricsQuery(), Figures(), []));
        Services.AddSingleton<IMetricsSource>(source);
        var cut = Render<Metrics>();

        cut.Find("input.filter-repo").Change("repo-a");
        cut.Find("input.filter-model").Change("opus");
        cut.Find("input.filter-since").Change("2026-11-01");
        cut.Find("input.filter-until").Change("2026-11-30");
        cut.Find("form.metrics-filters").Submit();

        var last = source.Queries[^1];
        Assert.Equal("repo-a", last.Repo);
        Assert.Equal("opus", last.Model);
        Assert.Equal(new DateOnly(2026, 11, 1), last.Since);
        Assert.Equal(new DateOnly(2026, 11, 30), last.Until);
    }

    [Fact]
    public void Top_bar_links_to_the_metrics_page()
    {
        Services.AddSingleton(new FactoryStateStore());

        var cut = Render<TopBar>();

        Assert.Equal("/metrics", cut.Find("a.nav-metrics").GetAttribute("href"));
    }
}
