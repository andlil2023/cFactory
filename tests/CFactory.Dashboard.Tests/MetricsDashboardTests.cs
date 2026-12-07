using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Dashboard.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class MetricsDashboardTests : BunitContext
{
    // Metrics prepares week views on the thread pool. Parallel CI can exceed bUnit's
    // one-second default even with an immediate fake source; keep assertions unchanged.
    private static readonly TimeSpan ReportTimeout = TimeSpan.FromSeconds(15);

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

    private static readonly DateOnly June1 = new(2026, 6, 1);
    private static readonly DateOnly June30 = new(2026, 6, 30);
    private static readonly ReliabilityRateDto Attempts = new(4d / 3, 4, 3, "started tasks", 0);
    private static readonly ReliabilityRateDto Acceptance = new(0.5, 1, 2, "started tasks", 1);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 7, 1, 1, 0, 0, TimeSpan.FromHours(2)).ToUniversalTime();
    }

    private FactoryStateStore Register(FakeMetrics source, bool connected = true)
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FactoryStateStore();
        if (connected) store.SetConnected("factory", new FactoryStateDto("box", []));
        Services.AddSingleton(store);
        Services.AddSingleton<TimeProvider>(new FixedClock());
        Services.AddSingleton<IReliabilityMetricsSource>(source);
        return store;
    }

    private static ReliabilityLinkReportDto Report(MetricsQuery query, MetricsDto legacy, bool empty = false)
    {
        var emptyTaskRate = new ReliabilityRateDto(null, 0, 0, "started tasks", 0);
        var noTasks = new ReliabilityTaskRatesDto(emptyTaskRate, emptyTaskRate);
        var tasks = new ReliabilityTaskMetricsDto(empty ? noTasks : new(Attempts, Acceptance), noTasks, 0);
        var outcomes = empty ? new ReliabilityOutcomesDto(0, 0, 0, 0, 0, 0, new(null, 0, 0, "runs", 0))
            : new ReliabilityOutcomesDto(3, 1, 1, 1, 0, 1, new(0.5, 1, 2, "runs", 0));
        static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
        return new(query, outcomes, query.Since is { } since ? Monday(since) : null, query.Until is { } until ? Monday(until) : null,
            empty ? [] : [new(2026, 23, outcomes, tasks)], legacy with { Query = query }, tasks,
            new(empty ? [] : [new("verification", "no-changes", 2)], [], []), new(0, empty ? 0 : 3),
            empty ? new(0, 0, 0, 0, 0, 0, 0, 0) : new(2, 1, 1, 1, 1, 2, 0, 0));
    }

    private sealed class FakeMetrics(MetricsDto? metrics = null) : IReliabilityMetricsSource
    {
        public List<MetricsQuery> Queries { get; } = [];
        public List<ReliabilityCaseQuery> CaseQueries { get; } = [];
        public Func<MetricsQuery, CancellationToken, Task<ReliabilityLinkReportDto>>? ReadReport { get; set; }
        public Func<ReliabilityCaseQuery, Task<ReliabilityCasePageDto>>? ReadCases { get; set; }

        public Task<ReliabilityLinkReportDto> GetReliabilityReportAsync(MetricsQuery query, long generation, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return ReadReport?.Invoke(query, cancellationToken) ?? Task.FromResult(Report(query, metrics ?? new(query, Figures(), [])));
        }

        public Task<ReliabilityCasePageDto> GetReliabilityCasesAsync(ReliabilityCaseQuery query, long generation, CancellationToken cancellationToken)
        {
            CaseQueries.Add(query);
            return ReadCases?.Invoke(query) ?? Task.FromResult(new ReliabilityCasePageDto(query, [], 0, null, null));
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

    [Theory]
    [InlineData(3, 1, 2, 6)]
    [InlineData(0, 0, 0, 0)]
    public void Metrics_page_shows_the_pull_request_figures(int completed, int abandoned, int active, int expectedBasis)
    {
        var figures = Figures() with
        {
            PrCompleted = completed, PrAbandoned = abandoned, PrActive = active, PrYield = new FigureDto(0.75, 4, 0),
            MergedAsIsRate = new FigureDto(0.5, 2, 0), PossibleRevertRate = new FigureDto(0.25, 4, 0),
        };
        var dto = new MetricsDto(new MetricsQuery(), figures, []);
        Register(new FakeMetrics(dto));

        var cut = Render<Metrics>();
        var text = cut.WaitForElement("table.totals-table", ReportTimeout).TextContent;
        Assert.Contains("Pull request yield", text);
        Assert.Contains("75", text);
        var prRow = Assert.Single(cut.FindAll("table.totals-table tbody tr"),
            row => row.FirstElementChild?.TextContent == "Pull requests (completed / abandoned / active)");
        Assert.Equal($"{completed} / {abandoned} / {active}", prRow.Children[1].TextContent.Trim());
        Assert.Equal($"based on {expectedBasis} PRs", prRow.Children[2].TextContent.Trim());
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
        Register(new FakeMetrics(new MetricsDto(new MetricsQuery(), figures, weeks)));

        var cut = Render<Metrics>();
        var row = cut.WaitForElement("table.weeks-table tbody tr", ReportTimeout);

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
        Register(source);

        var cut = Render<Metrics>();

        Assert.Contains("2 left out", cut.WaitForElement("table.totals-table", ReportTimeout).TextContent);
        Assert.Contains("Notional cost per succeeded run", cut.Markup);
        Assert.Contains("2026-W48", cut.Find("table.weeks-table").TextContent);
        var costRow = cut.FindAll("table.totals-table tr")
            .Single(r => r.QuerySelector("td")?.TextContent == "Notional cost per succeeded run");
        Assert.Equal("-", costRow.QuerySelectorAll("td")[1].TextContent);
        var weekRow = cut.FindAll("table.weeks-table tbody tr").Single();
        var weeklyCost = weekRow.QuerySelector("td.week-cost")!.TextContent;
        Assert.StartsWith("-", weeklyCost);
        Assert.Contains("(2 unknown)", weeklyCost);
    }

    [Fact]
    public async Task Metrics_page_passes_the_filters_on()
    {
        var source = new FakeMetrics(new MetricsDto(new MetricsQuery(), Figures(), []));
        Register(source);
        var cut = Render<Metrics>();

        var initial = Assert.Single(source.Queries);
        Assert.Equal(new MetricsQuery(Since: June1, Until: June30), initial);
        Assert.Equal("2026-06-01", cut.Find("input.filter-since").GetAttribute("value"));
        Assert.Equal("2026-06-30", cut.Find("input.filter-until").GetAttribute("value"));
        cut.WaitForElement(".reliability-weeks", ReportTimeout);
        await cut.InvokeAsync(() => cut.Find("input.filter-repo").ChangeAsync(new ChangeEventArgs { Value = "repo-a" }));
        await cut.InvokeAsync(() => cut.Find("input.filter-model").ChangeAsync(new ChangeEventArgs { Value = "opus" }));
        await cut.InvokeAsync(() => cut.Find("input.filter-since").ChangeAsync(new ChangeEventArgs { Value = "2026-11-01" }));
        await cut.InvokeAsync(() => cut.Find("input.filter-until").ChangeAsync(new ChangeEventArgs { Value = "2026-11-30" }));
        await cut.InvokeAsync(() => cut.Find("form.metrics-filters").TriggerEventAsync("onsubmit", EventArgs.Empty));

        Assert.Equal(2, source.Queries.Count);
        var last = source.Queries[^1];
        Assert.Equal("repo-a", last.Repo);
        Assert.Equal("opus", last.Model);
        Assert.Equal(new DateOnly(2026, 11, 1), last.Since);
        Assert.Equal(new DateOnly(2026, 11, 30), last.Until);
    }

    [Theory]
    [InlineData("model-a")]
    [InlineData(null)]
    public async Task Returning_from_a_case_timeline_restores_applied_filters_from_the_metrics_history_url(string? model)
    {
        var source = new FakeMetrics
        {
            ReadCases = query => Task.FromResult(new ReliabilityCasePageDto(query,
                [new(new(27, 9), 1, 1, null, 0, "Stopped", false, null, null)], 1, null, null)),
        };
        Register(source);
        Services.AddSingleton<ITaskTimelineSource>(new MissingTimeline());
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("/metrics");
        RenderFragment<RouteData> found = route => builder =>
        {
            builder.OpenComponent<RouteView>(0);
            builder.AddAttribute(1, nameof(RouteView.RouteData), route);
            builder.CloseComponent();
        };
        var router = Render<Router>(p => p.Add(c => c.AppAssembly, typeof(Metrics).Assembly).Add(c => c.Found, found));
        var metrics = router.FindComponent<Metrics>();
        var originalPage = metrics.Instance;
        metrics.WaitForElement(".reliability-weeks", ReportTimeout);
        // Keep element lookup and event dispatch together: URL navigation can re-render the form.
        await metrics.InvokeAsync(() => metrics.Find(".filter-repo").ChangeAsync(new ChangeEventArgs { Value = "repo & co" }));
        if (model is not null)
            await metrics.InvokeAsync(() => metrics.Find(".filter-model").ChangeAsync(new ChangeEventArgs { Value = model }));
        await metrics.InvokeAsync(() => metrics.Find(".filter-since").ChangeAsync(new ChangeEventArgs { Value = "" }));
        await metrics.InvokeAsync(() => metrics.Find(".filter-until").ChangeAsync(new ChangeEventArgs { Value = "2026-07-14" }));
        await metrics.InvokeAsync(() => metrics.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        metrics.WaitForElement(".totals-table", ReportTimeout);
        await metrics.InvokeAsync(() => metrics.Find(".filter-repo").ChangeAsync(new ChangeEventArgs { Value = "unsaved" }));
        await metrics.InvokeAsync(() => metrics.Find("button[aria-label^='verification / no-changes:']").ClickAsync(new MouseEventArgs()));
        var savedUrl = nav.Uri;
        var applied = new MetricsQuery("repo & co", model, Until: new DateOnly(2026, 7, 14));
        Assert.Equal(applied, Assert.Single(source.CaseQueries).Filter);
        var href = metrics.Find(".reliability-cases tbody th a").GetAttribute("href");
        nav.NavigateTo(href!);
        router.WaitForAssertion(() => Assert.Equal(9, router.FindComponent<TaskTimeline>().Instance.TaskNumber));

        // Simulate the browser restoring the prior history location, not the in-page Back to figures action.
        nav.NavigateTo(savedUrl);
        router.WaitForAssertion(() => Assert.NotSame(originalPage, router.FindComponent<Metrics>().Instance));
        var restored = router.FindComponent<Metrics>();
        restored.WaitForElement(".totals-table", ReportTimeout);
        Assert.Equal(applied, source.Queries[^1]);
        Assert.Equal("repo & co", restored.Find(".filter-repo").GetAttribute("value"));
        Assert.Equal(model ?? "", Assert.IsAssignableFrom<AngleSharp.Html.Dom.IHtmlInputElement>(restored.Find(".filter-model")).Value);
        Assert.Empty(Assert.IsAssignableFrom<AngleSharp.Html.Dom.IHtmlInputElement>(restored.Find(".filter-since")).Value);
        Assert.Equal("2026-07-14", restored.Find(".filter-until").GetAttribute("value"));
    }

    private sealed class MissingTimeline : ITaskTimelineSource
    {
        public Task<TaskTimelineDto?> GetTaskTimelineAsync(TaskTimelineQuery query, long connectionGeneration, CancellationToken cancellationToken) =>
            Task.FromResult<TaskTimelineDto?>(null);
    }

    [Fact]
    public async Task Invalid_dates_are_visible_and_do_not_replace_the_applied_range()
    {
        var source = new FakeMetrics();
        Register(source);
        var cut = Render<Metrics>();
        cut.WaitForElement(".reliability-weeks", ReportTimeout);

        await cut.InvokeAsync(() => cut.Find(".filter-since").ChangeAsync(new ChangeEventArgs { Value = "2026-02-30" }));
        await cut.InvokeAsync(() => cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        Assert.Contains("Enter valid UTC dates", cut.Find(".metrics-validation").TextContent);
        Assert.Single(source.Queries);
        Assert.Contains("2026-06-01 to 2026-06-30", cut.Find(".metrics-applied").TextContent);

        await cut.InvokeAsync(() => cut.Find(".filter-since").ChangeAsync(new ChangeEventArgs { Value = "2026-07-01" }));
        await cut.InvokeAsync(() => cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        Assert.Contains("Since must not be after Until", cut.Find(".metrics-validation").TextContent);
        Assert.Single(source.Queries);

        await cut.InvokeAsync(() => cut.Find(".filter-since").ChangeAsync(new ChangeEventArgs { Value = "" }));
        await cut.InvokeAsync(() => cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        Assert.Empty(cut.FindAll(".metrics-validation"));
        Assert.Equal(new MetricsQuery(Until: June30), source.Queries[^1]);
        Assert.Contains("open to 2026-06-30", cut.Find(".metrics-applied").TextContent);
    }

    [Fact]
    public void Weekly_bars_agree_with_table_values_and_show_the_rate_bases_and_unknowns()
    {
        Register(new FakeMetrics());
        var cut = Render<Metrics>();
        var acceptance = cut.WaitForElement(".reliability-task-weeks tbody tr:first-child td:nth-child(3)", ReportTimeout);
        var attempts = cut.Find(".reliability-task-weeks tbody tr:first-child td:nth-child(4)");
        Assert.Contains("50", acceptance.TextContent);
        Assert.Equal("width:50%", acceptance.QuerySelector(".reliability-trend > span")!.GetAttribute("style"));
        Assert.Matches(@"1\s*/\s*2 started tasks;\s*1 unknown", acceptance.TextContent);
        Assert.Contains("1.33", attempts.TextContent);
        Assert.Equal("width:100%", attempts.QuerySelector(".reliability-trend > span")!.GetAttribute("style"));
        Assert.Matches(@"4\s*/\s*3 started tasks;\s*0 unknown", attempts.TextContent);
        var week = cut.Find(".reliability-weeks tbody tr:first-child");
        Assert.Contains("2026-W23", week.TextContent);
        Assert.Equal("1", week.QuerySelector("td:nth-child(7) button")!.TextContent);
        Assert.Equal("width:33.33%", week.QuerySelector("td:nth-child(7) .reliability-trend > span")!.GetAttribute("style"));
        Assert.Contains("Partial data", cut.Markup);
        Assert.Contains("Final-review fix tasks", cut.Markup);
        Assert.Contains("Categories may overlap", cut.Markup);
        Assert.Contains("Blocker resolution unclassified / unavailable", cut.Markup);
    }

    [Fact]
    public void Incomplete_attempts_keep_nonzero_observations_without_showing_a_mean()
    {
        var source = new FakeMetrics
        {
            ReadReport = (query, _) =>
            {
                var report = Report(query, new(query, Figures(), []));
                var tasks = report.TaskMetrics with { AllStartedTasks = new(Attempts with { Value = null, Unknown = 1 }, Acceptance) };
                return Task.FromResult(report with { TaskMetrics = tasks, PopulatedWeeks = [report.PopulatedWeeks[0] with { TaskMetrics = tasks }] });
            },
        };
        Register(source);
        var cut = Render<Metrics>();
        var attempts = cut.WaitForElement(".reliability-task-weeks tbody tr:first-child td:nth-child(4)", ReportTimeout);
        Assert.Contains("Unavailable", attempts.TextContent);
        Assert.Matches(@"4\s*/\s*3 started tasks;\s*1 unknown", attempts.TextContent);
        Assert.Null(attempts.QuerySelector(".reliability-trend"));
    }

    [Fact]
    public async Task Bounded_empty_weeks_show_zero_outcomes_and_unavailable_rates_and_can_be_paged()
    {
        var source = new FakeMetrics { ReadReport = (query, _) => Task.FromResult(Report(query,
            new(query, Figures() with { Runs = 0, Succeeded = 0, Failed = 0 }, []), empty: true)) };
        Register(source);
        var cut = Render<Metrics>();
        var first = cut.WaitForElement(".reliability-weeks tbody tr:first-child", ReportTimeout);
        Assert.Contains("No finished runs match", cut.Markup);
        Assert.Equal("0", first.QuerySelector("td:nth-child(2) button")!.TextContent);
        var rate = first.QuerySelector("td:last-child")!;
        Assert.Contains("Unavailable", rate.TextContent);
        Assert.Matches(@"0\s*/\s*0 runs;\s*0 unknown", rate.TextContent);
        Assert.Null(rate.QuerySelector(".reliability-trend"));
        Assert.Equal(5, cut.FindAll(".reliability-weeks tbody tr").Count);

        // Resolve and dispatch on the renderer so a background render cannot stale the handler ID.
        await cut.InvokeAsync(() => cut.Find(".filter-until").ChangeAsync(new ChangeEventArgs { Value = "2026-12-08" }));
        await cut.InvokeAsync(() => cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        cut.WaitForElement(".weeks-next:not([disabled])", ReportTimeout);
        await cut.InvokeAsync(() => cut.Find(".weeks-next:not([disabled])").ClickAsync(new MouseEventArgs()));
        Assert.Equal("2026-W49", cut.Find(".reliability-weeks tbody th").TextContent);
        Assert.Equal(2, cut.FindAll(".reliability-weeks tbody tr").Count);
        Assert.True(cut.Find(".weeks-next").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Weekly_basis_and_category_drilldowns_keep_the_applied_filters_and_link_exact_tasks_and_runs()
    {
        var source = new FakeMetrics
        {
            ReadCases = query =>
            {
                var offset = (query.Page - 1) * query.PageSize;
                IReadOnlyList<ReliabilityCaseDto> rows = query.Figure == ReliabilityFigure.Reported
                    ? [new(new(27, null), null, null, null, 0, "Stopped", true, null, null)]
                    : Enumerable.Range(offset, Math.Min(query.PageSize, 101 - offset)).Select(i =>
                        new ReliabilityCaseDto(new(27 + i, 9), null, 1, 2, 1, "Stopped", true,
                            new(9, 3, 0, "A recorded blocker", "Example.cs", 7, null, "AC1"),
                            query.Figure == ReliabilityFigure.FeedbackEvents ? new(ReliabilityEvidenceKind.Feedback, 42) : null)).ToArray();
                return Task.FromResult(new ReliabilityCasePageDto(query, rows, query.Figure == ReliabilityFigure.Reported ? 1 : 101,
                    query.Page > 1 ? query.Page - 1 : null, query.Figure != ReliabilityFigure.Reported && query.Page < 3 ? query.Page + 1 : null));
            },
        };
        Register(source);
        var cut = Render<Metrics>();
        cut.WaitForElement(".reliability-task-weeks", ReportTimeout);
        await cut.InvokeAsync(() => cut.Find(".filter-repo").ChangeAsync(new ChangeEventArgs { Value = "repo-a" }));
        await cut.InvokeAsync(() => cut.Find(".filter-model").ChangeAsync(new ChangeEventArgs { Value = "model-a" }));
        await cut.InvokeAsync(() => cut.Find("form").TriggerEventAsync("onsubmit", EventArgs.Empty));
        // Unsubmitted edits must not change figure or case scope.
        await cut.InvokeAsync(() => cut.Find(".filter-repo").ChangeAsync(new ChangeEventArgs { Value = "draft-only" }));
        cut.WaitForElement("button[aria-label^='First-attempt review acceptance — observed denominator · 2026-W23:']", ReportTimeout);
        await cut.InvokeAsync(() => cut.Find("button[aria-label^='First-attempt review acceptance — observed denominator · 2026-W23:']").ClickAsync(new MouseEventArgs()));
        var initial = Assert.Single(source.CaseQueries);
        Assert.Equal(new ReliabilityCaseQuery(new("repo-a", "model-a", June1, June30), ReliabilityFigure.FirstAttemptReviewAcceptance,
            ReliabilityBasis.Denominator, 2026, 23), initial);
        var row = cut.WaitForElement(".reliability-cases tbody tr:first-child", ReportTimeout);
        Assert.Equal("/runs/27/tasks/9", row.QuerySelector("th a")!.GetAttribute("href"));
        Assert.Equal("/runs/27/tasks/9#review-3-finding-0", row.QuerySelector("td:nth-child(5) a")!.GetAttribute("href"));
        Assert.Contains("Final-review fix task (round 2)", row.TextContent);
        Assert.Contains("Unavailable", row.TextContent);
        Assert.Contains("1 observed", row.TextContent);
        Assert.Contains("Reported completed outside factory", row.TextContent);
        Assert.Equal("1", row.QuerySelector("td:nth-child(3)")!.TextContent);
        await cut.InvokeAsync(() => cut.Find(".cases-next").ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => cut.Find(".cases-next").ClickAsync(new MouseEventArgs()));
        Assert.Equal(initial with { Page = 3 }, source.CaseQueries[^1]);
        Assert.Single(cut.FindAll(".reliability-cases tbody tr"));
        Assert.Equal("true", cut.Find(".cases-next").GetAttribute("aria-disabled"));
        await cut.InvokeAsync(() => cut.Find(".cases-prev").ClickAsync(new MouseEventArgs()));
        Assert.Equal(initial with { Page = 2 }, source.CaseQueries[^1]);
        await cut.InvokeAsync(() => cut.Find(".case-sort").ChangeAsync(new ChangeEventArgs { Value = nameof(ReliabilityCaseSort.RunTaskAscending) }));
        Assert.Equal(initial with { Sort = ReliabilityCaseSort.RunTaskAscending }, source.CaseQueries[^1]);

        await cut.InvokeAsync(() => cut.Find(".cases-back").ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => cut.Find("button[aria-label^='verification / no-changes:']").ClickAsync(new MouseEventArgs()));
        Assert.Equal(new ReliabilityCaseQuery(initial.Filter, ReliabilityFigure.FeedbackEvents, Source: "verification", Reason: "no-changes"), source.CaseQueries[^1]);
        Assert.NotNull(cut.Find(".reliability-cases a[href='/runs/27/tasks/9#feedback-42']"));

        await cut.InvokeAsync(() => cut.Find(".cases-back").ClickAsync(new MouseEventArgs()));
        await cut.InvokeAsync(() => cut.Find("button[aria-label^='Reported completed outside factory · 2026-W23:']").ClickAsync(new MouseEventArgs()));
        Assert.Equal(new ReliabilityCaseQuery(initial.Filter, ReliabilityFigure.Reported, IsoYear: 2026, IsoWeek: 23), source.CaseQueries[^1]);
        var link = cut.Find(".reliability-cases tbody th a");
        Assert.Equal("/runs/27", link.GetAttribute("href"));
        Assert.Equal("Run #27", link.TextContent);
    }

    [Theory]
    [InlineData("Outer attempts per started task — final-review fix tasks — unknown coverage · 2026-W23:", ReliabilityFigure.AttemptsPerStartedTask, ReliabilityBasis.Unknown, true, true)]
    [InlineData("Recorded regression findings:", ReliabilityFigure.RecordedRegressionFindings, ReliabilityBasis.All, false, false)]
    [InlineData("Legacy Notional cost per succeeded run — observed coverage:", ReliabilityFigure.LegacyCostPerSucceededRun, ReliabilityBasis.Observed, false, false)]
    public async Task Figure_selectors_keep_their_evidence_basis(string label, ReliabilityFigure figure, ReliabilityBasis basis, bool fixes, bool weekly)
    {
        var source = new FakeMetrics { ReadCases = _ => Task.FromException<ReliabilityCasePageDto>(new InvalidOperationException("query failed")) };
        Register(source);
        var cut = Render<Metrics>();
        cut.WaitForElement($"button[aria-label^='{label}']", ReportTimeout);
        await cut.InvokeAsync(() => cut.Find($"button[aria-label^='{label}']").ClickAsync(new MouseEventArgs()));
        var query = new ReliabilityCaseQuery(new(Since: June1, Until: June30), figure, basis,
            IsoYear: weekly ? 2026 : null, IsoWeek: weekly ? 23 : null, FinalReviewFixOnly: fixes);
        Assert.Equal(query, Assert.Single(source.CaseQueries));
        Assert.Contains("Could not load cases", cut.Find("[role=alert]").TextContent);

        source.ReadCases = null;
        await cut.InvokeAsync(() => cut.Find(".cases-retry").ClickAsync(new MouseEventArgs()));
        Assert.Equal(query, source.CaseQueries[^1]);
        Assert.Contains("No cases on this page", cut.Markup);
    }

    [Fact]
    public void Report_loading_disconnection_and_connected_errors_are_distinct_and_retry_recovers()
    {
        var answer = new TaskCompletionSource<ReliabilityLinkReportDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        var source = new FakeMetrics { ReadReport = (_, token) => answer.Task.WaitAsync(token) };
        var store = Register(source, connected: false);
        var cut = Render<Metrics>();
        Assert.Contains("factory is disconnected", cut.Find("[role=status]").TextContent);
        Assert.Empty(source.Queries);

        store.SetConnected("factory", new("box", []));
        cut.WaitForAssertion(() => Assert.Contains("Loading metrics", cut.Find("[role=status]").TextContent));
        answer.SetException(new InvalidOperationException("query failed"));
        cut.WaitForAssertion(() => Assert.Contains("connected factory", cut.Find("[role=alert]").TextContent));
        Assert.Empty(cut.FindAll(".totals-table"));

        source.ReadReport = null;
        cut.Find(".metrics-retry").Click();
        cut.WaitForElement(".totals-table", ReportTimeout);
        store.SetDisconnected("factory");
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("factory is disconnected", cut.Find("[role=status]").TextContent);
            Assert.Empty(cut.FindAll(".totals-table"));
        });
    }

    [Fact]
    public void Top_bar_links_to_the_metrics_page()
    {
        Services.AddSingleton(new FactoryStateStore());

        var cut = Render<TopBar>();

        Assert.Equal("/metrics", cut.Find("a.nav-metrics").GetAttribute("href"));
    }
}
