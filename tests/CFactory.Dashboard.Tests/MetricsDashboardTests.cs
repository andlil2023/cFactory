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
