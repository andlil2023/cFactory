using CFactory.Core.Metrics;

namespace CFactory.Core.Tests;

public class MetricsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 2, 8, 0, 0, TimeSpan.Zero); // a Monday, ISO week 45

    private static long nextId = 1;

    private static Run MakeRun(RunState state, DateTimeOffset? finished, string repo = "x", bool recorded = true,
        TimeSpan? duration = null) =>
        new(nextId++, "text", "t", PbiSnapshot.Create("p"), state, null, T0, finished is null ? null : (finished - (duration ?? TimeSpan.FromHours(1))),
            finished, repo, MetricsRecorded: recorded);

    private static AgentExecution Exec(Run run, string role, int attempt = 1, int? task = null, decimal? cost = 1m,
        string model = "m1", ExecutionState state = ExecutionState.Succeeded, int input = 100, int output = 10) =>
        new(nextId++, run.Id, "s", role, model, state, T0, T0, input, output, null, attempt, task,
            CacheCreationTokens: 5, CacheReadTokens: 50, CostUsd: cost, Turns: 1, ApiDurationMs: 1);

    private static PlanTask Done(int number, int? added = 10, int? removed = 2) =>
        new(number, 1, "t" + number, "d", [], [], TaskState.Done, "sha", [], null, null, added, removed);

    private static RunMetricsData Data(Run run, IEnumerable<AgentExecution>? executions = null, IEnumerable<PlanTask>? tasks = null,
        IEnumerable<StoredFeedback>? feedback = null, IEnumerable<RunPause>? pauses = null,
        IEnumerable<Intervention>? interventions = null, IEnumerable<Review>? reviews = null) =>
        new(run, (executions ?? []).ToList(), (tasks ?? []).ToList(), [], (feedback ?? []).ToList(), (reviews ?? []).ToList(), [],
            null, (pauses ?? []).ToList(), (interventions ?? []).ToList());

    private static StoredFeedback Fb(string source, string reason) =>
        new("implement", 1, AttemptFeedback.Create(1, source, reason, "s", null, []));

    private static Intervention Iv(Run run, string kind) => new(nextId++, run.Id, kind, T0, null);

    [Fact]
    public void Benchmark_runs_are_left_out_unless_include_bench_is_set()
    {
        var plain = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var bench = MakeRun(RunState.Succeeded, T0.AddHours(2)) with { BenchId = 7 };
        var runs = new[] { Data(plain), Data(bench) };

        Assert.Equal(1, FactoryMetrics.Compute(runs).Total.Runs);
        Assert.Equal(1, FactoryMetrics.Compute(runs, new MetricsFilter()).Total.Runs);
        Assert.Equal(2, FactoryMetrics.Compute(runs, new MetricsFilter(IncludeBench: true)).Total.Runs);
    }

    [Fact]
    public void First_pass_yield_and_attempts_per_task()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var data = Data(run,
            [Exec(run, "implement", 1, 1), Exec(run, "implement", 1, 2), Exec(run, "implement", 2, 2), Exec(run, "implement", 3, 2),
             Exec(run, "implement", 3, 2, state: ExecutionState.Limited)],
            [Done(1), Done(2)]);
        var card = RunScorecard.Compute(data);
        Assert.Equal(0.5, card.FirstPassYield);
        Assert.Equal(2.0, card.AttemptsPerCommittedTask);
        Assert.Equal(2, card.CommittedTasks);
    }

    [Fact]
    public void Limited_attempts_do_not_count()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var card = RunScorecard.Compute(Data(run,
            [Exec(run, "implement", 2, 1, state: ExecutionState.Limited), Exec(run, "implement", 1, 1)], [Done(1)]));
        Assert.Equal(1.0, card.FirstPassYield);
    }

    [Fact]
    public void Rejections_are_grouped_by_cause()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var card = RunScorecard.Compute(Data(run, feedback:
        [
            Fb("implement", "no-changes"), Fb("test", "exit-code"), Fb("test", "timeout"), Fb("build", "exit-code"),
            Fb("review", "review-rejected"), Fb("x", "whatever"),
        ]));
        Assert.Equal(1, card.Rejections["no-change"]);
        Assert.Equal(2, card.Rejections["verify:test"]);
        Assert.Equal(1, card.Rejections["verify:build"]);
        Assert.Equal(1, card.Rejections["review"]);
        Assert.Equal(1, card.Rejections["other"]);
    }

    [Fact]
    public void Open_outcome_for_unfinished_and_review_failed()
    {
        Assert.Equal(ScorecardOutcome.Open, RunScorecard.Compute(Data(MakeRun(RunState.ReviewFailed, null))).Outcome);
        Assert.Equal(ScorecardOutcome.Open, RunScorecard.Compute(Data(MakeRun(RunState.Running, null))).Outcome);
        Assert.Equal(ScorecardOutcome.Failed, RunScorecard.Compute(Data(MakeRun(RunState.Failed, T0))).Outcome);
    }

    [Fact]
    public void Active_time_is_wall_clock_minus_paused()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(5), duration: TimeSpan.FromHours(5));
        var start = run.StartedAt!.Value;
        var pauses = new[]
        {
            new RunPause(run.Id, start.AddHours(1), start.AddHours(2), "usage limit"),
            new RunPause(run.Id, start.AddHours(3), start.AddHours(3.5), "usage limit"),
        };
        var card = RunScorecard.Compute(Data(run, pauses: pauses));
        Assert.Equal(TimeSpan.FromHours(5), card.WallClock);
        Assert.Equal(TimeSpan.FromHours(1.5), card.Paused);
        Assert.Equal(TimeSpan.FromHours(3.5), card.Active);
    }

    [Fact]
    public void Older_run_paused_time_is_zero_or_unknown()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2), recorded: false);
        Assert.Equal(TimeSpan.Zero, RunScorecard.Compute(Data(run, [Exec(run, "implement")])).Paused);
        var limited = RunScorecard.Compute(Data(run, [Exec(run, "implement", state: ExecutionState.Limited)]));
        Assert.Null(limited.Paused);
        Assert.Null(limited.Active);
    }

    [Fact]
    public void Unknown_cost_is_not_summed_as_zero()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var card = RunScorecard.Compute(Data(run,
            [Exec(run, "implement", cost: 2m), Exec(run, "review", cost: null), Exec(run, "factory", cost: null)]));
        Assert.Null(card.Cost);
        Assert.Equal(2m, card.UsageByRole.Single(r => r.Role == "implement").Cost);
        Assert.Null(card.UsageByRole.Single(r => r.Role == "review").Cost);
    }

    [Fact]
    public void Lines_are_unknown_when_a_task_has_none()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var card = RunScorecard.Compute(Data(run, tasks: [Done(1), Done(2, null, null)]));
        Assert.Null(card.LinesAdded);
        var known = RunScorecard.Compute(Data(run, tasks: [Done(1), Done(2, 5, 1)]));
        Assert.Equal(15, known.LinesAdded);
        Assert.Equal(3, known.LinesRemoved);
    }

    [Fact]
    public void Review_panel_uses_latest_round_and_latest_review()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        Review R(long id, int round, string reviewer, ReviewStatus status) =>
            new(1, 1, true, "s", [], []) { Id = id, Round = round, Reviewer = reviewer, Status = status };
        var card = RunScorecard.Compute(Data(run, reviews:
            [R(1, 1, "a", ReviewStatus.Fail), R(2, 2, "a", ReviewStatus.Error), R(3, 2, "a", ReviewStatus.Pass), R(4, 2, "b", ReviewStatus.Fail)]));
        Assert.Equal(2, card.ReviewRounds);
        Assert.Equal(ReviewStatus.Pass, card.Reviewers.Single(r => r.Reviewer == "a").Status);
        Assert.Equal(ReviewStatus.Fail, card.Reviewers.Single(r => r.Reviewer == "b").Status);
    }

    [Fact]
    public void Cost_per_succeeded_run_includes_failed_runs()
    {
        var ok = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var bad = MakeRun(RunState.Failed, T0.AddHours(3));
        var stopped = MakeRun(RunState.Stopped, T0.AddHours(4));
        var figures = FactoryMetrics.Compute([
            Data(ok, [Exec(ok, "implement", cost: 2m)]),
            Data(bad, [Exec(bad, "implement", cost: 3m)]),
            Data(stopped, [Exec(stopped, "implement", cost: 1m)])]).Total;
        Assert.Equal(6m, figures.CostPerSucceededRun.Value);
        Assert.Equal(3, figures.CostPerSucceededRun.BasedOn);
        Assert.Equal(0, figures.CostPerSucceededRun.LeftOut);
        Assert.Equal(0.5, figures.SuccessRate.Value);
        Assert.Equal(1, figures.Stopped);
        Assert.Equal(2, figures.SuccessRate.BasedOn);
    }

    [Fact]
    public void Unknown_cost_run_is_left_out_and_counted()
    {
        var ok = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var ok2 = MakeRun(RunState.Succeeded, T0.AddHours(3));
        var bad = MakeRun(RunState.Failed, T0.AddHours(4));
        var figures = FactoryMetrics.Compute([
            Data(ok, [Exec(ok, "implement", cost: 4m)]),
            Data(ok2, [Exec(ok2, "implement", cost: null)]),
            Data(bad, [Exec(bad, "implement", cost: 2m)])]).Total;
        Assert.Equal(6m, figures.CostPerSucceededRun.Value); // (4 + 2) / 1: the unknown run is out of numerator and denominator
        Assert.Equal(2, figures.CostPerSucceededRun.BasedOn);
        Assert.Equal(1, figures.CostPerSucceededRun.LeftOut);
        Assert.Equal(220.0, figures.TokensPerSucceededRun.Value); // 2 known runs x 110 tokens / 1 succeeded
        Assert.Equal(2, figures.TokensPerSucceededRun.BasedOn);
        Assert.Equal(1, figures.TokensPerSucceededRun.LeftOut);
    }

    [Fact]
    public void Cost_per_100_lines_leaves_out_runs_without_lines_and_older_runs_in_interventions()
    {
        var ok = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var old = MakeRun(RunState.Succeeded, T0.AddHours(3), recorded: false);
        var bad = MakeRun(RunState.Failed, T0.AddHours(4));
        var figures = FactoryMetrics.Compute([
            Data(ok, [Exec(ok, "implement", cost: 3m)], [Done(1, 40, 10)], interventions: [Iv(ok, "accept")]),
            Data(old, [Exec(old, "implement", cost: 5m)], [Done(1, null, null)]),
            Data(bad, [Exec(bad, "implement", cost: 2m)])]).Total;
        Assert.Equal(10m, figures.CostPer100ChangedLines.Value); // (3 + 2) / 50 * 100
        Assert.Equal(2, figures.CostPer100ChangedLines.BasedOn);
        Assert.Equal(1, figures.CostPer100ChangedLines.LeftOut);
        Assert.Equal(0.5, figures.InterventionsPerRun.Value); // 1 intervention over the 2 recorded runs
        Assert.Equal(1, figures.InterventionsPerRun.LeftOut);
        Assert.Equal(0.0, figures.RunsWithoutIntervention.Value);
        Assert.Equal(1, figures.RunsWithoutIntervention.LeftOut);
    }

    [Fact]
    public void Tasks_with_unknown_attempts_are_left_out_of_yield()
    {
        var a = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var b = MakeRun(RunState.Succeeded, T0.AddHours(3));
        var c = MakeRun(RunState.Succeeded, T0.AddHours(4));
        var figures = FactoryMetrics.Compute([
            Data(a, [Exec(a, "implement", 1, 1)], [Done(1)]),
            Data(b, [], [Done(1)]), // no implement execution: attempts unknown
            Data(c)]).Total; // no tasks: neither based on nor left out
        Assert.Equal(1.0, figures.FirstPassYield.Value);
        Assert.Equal(1, figures.FirstPassYield.BasedOn);
        Assert.Equal(1, figures.FirstPassYield.LeftOut);
    }

    [Fact]
    public void Active_time_median_and_p90_of_succeeded_runs_only()
    {
        var runs = new List<RunMetricsData>();
        foreach (var hours in new[] { 1, 2, 3, 4, 10 })
            runs.Add(Data(MakeRun(RunState.Succeeded, T0.AddDays(1), duration: TimeSpan.FromHours(hours))));
        runs.Add(Data(MakeRun(RunState.Failed, T0.AddDays(1), duration: TimeSpan.FromHours(100))));
        var total = FactoryMetrics.Compute(runs).Total;
        Assert.Equal(TimeSpan.FromHours(3), total.ActiveTimeMedian.Value);
        Assert.Equal(TimeSpan.FromHours(10), total.ActiveTimeP90.Value);
        Assert.Equal(5, total.ActiveTimeMedian.BasedOn);
    }

    [Fact]
    public void Top_rejection_causes_are_five_most_frequent()
    {
        var run = MakeRun(RunState.Succeeded, T0.AddHours(2));
        var feedback = new List<StoredFeedback>();
        for (var i = 0; i < 7; i++)
            for (var n = 0; n < 7 - i; n++) feedback.Add(Fb("v" + i, "exit-code"));
        var top = FactoryMetrics.Compute([Data(run, feedback: feedback)]).Total.TopRejectionCauses;
        Assert.Equal(5, top.Count);
        Assert.Equal(new CauseCount("verify:v0", 7), top[0]);
        Assert.Equal("verify:v4", top[4].Cause);
    }

    [Fact]
    public void Filters_and_iso_weeks()
    {
        var yearEnd = new DateTimeOffset(2026, 12, 31, 23, 0, 0, TimeSpan.Zero); // ISO 2026-W53
        var yearStart = new DateTimeOffset(2027, 1, 3, 1, 0, 0, TimeSpan.Zero);  // still 2026-W53 (Sunday)
        var nextWeek = new DateTimeOffset(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);   // 2027-W01
        var a = MakeRun(RunState.Succeeded, yearEnd);
        var b = MakeRun(RunState.Failed, yearStart);
        var c = MakeRun(RunState.Succeeded, nextWeek, repo: "y");
        var d = MakeRun(RunState.Succeeded, nextWeek);
        var running = MakeRun(RunState.Running, null);
        var noRepo = new Run(nextId++, "text", "t", PbiSnapshot.Create("p"), RunState.Succeeded, null, T0, T0, nextWeek);
        var all = new[]
        {
            Data(a, [Exec(a, "implement", model: "m1")]), Data(b, [Exec(b, "implement", model: "m2")]),
            Data(c, [Exec(c, "implement", model: "m1")]), Data(d), Data(running), Data(noRepo),
        };

        var report = FactoryMetrics.Compute(all);
        Assert.Equal(4, report.Total.Runs);
        Assert.Equal(["2026-W53", "2027-W01"], report.Weeks.Select(w => w.Label));
        Assert.Equal(2, report.Weeks[0].Figures.Runs);

        Assert.Equal(1, FactoryMetrics.Compute(all, new MetricsFilter(Repo: "y")).Total.Runs);
        Assert.Equal(2, FactoryMetrics.Compute(all, new MetricsFilter(Model: "m1")).Total.Runs);
        Assert.Equal(1, FactoryMetrics.Compute(all, new MetricsFilter(Model: "m2")).Total.Runs);

        // since and until are inclusive whole days.
        var since = new DateOnly(2027, 1, 3);
        Assert.Equal(3, FactoryMetrics.Compute(all, new MetricsFilter(Since: since)).Total.Runs);
        Assert.Equal(2, FactoryMetrics.Compute(all, new MetricsFilter(Until: since)).Total.Runs);
        Assert.Equal(1, FactoryMetrics.Compute(all, new MetricsFilter(Since: since, Until: since)).Total.Runs);
    }
}
