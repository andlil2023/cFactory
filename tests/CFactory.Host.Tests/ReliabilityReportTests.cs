using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using CFactory.Core.Tests;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class ReliabilityReportTests
{
    private const string PathToReport = "/api/metrics/reliability";

    [Fact]
    public async Task Empty_cohort_only_has_a_week_spine_when_both_bounds_are_explicit()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        foreach (var filter in new[] { "", "?since=2020-12-31", "?until=2021-01-04" })
        {
            var report = await ReadAsync(factory, filter);
            Assert.Empty(report.Weeks);
            AssertEmpty(report.Total);
        }

        var bounded = await ReadAsync(factory, "?since=2020-12-31&until=2021-01-04");
        Assert.Equal(new[] { (2020, 53), (2021, 1) }, bounded.Weeks.Select(w => (w.IsoYear, w.IsoWeek)));
        Assert.All(bounded.Weeks, w => AssertEmpty(w.Outcomes));
        AssertEmpty(bounded.Total);
        Assert.Empty(bounded.Legacy.Weeks); // The legacy series still contains populated weeks only.

        var lastDay = await ReadAsync(factory, "?since=9999-12-31&until=9999-12-31");
        AssertEmpty(Assert.Single(lastDay.Weeks).Outcomes);
    }

    [Fact]
    public async Task Dispatch_selects_the_exact_cohort_before_loading_evidence_and_never_reads_output()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var lower = new DateTimeOffset(2020, 12, 28, 0, 0, 0, TimeSpan.Zero);
        var upper = new DateTimeOffset(2021, 1, 12, 0, 0, 0, TimeSpan.Zero).AddTicks(-1);
        var success = await SeedAsync(RunState.Succeeded, lower.ToOffset(TimeSpan.FromHours(-5)));
        var failed = await SeedAsync(RunState.Failed, lower.AddHours(1));
        var stopped = await SeedAsync(RunState.Stopped, upper.ToOffset(TimeSpan.FromHours(2)));
        var needs = await SeedAsync(RunState.NeedsClarification, upper);

        var rejected = new[]
        {
            await SeedAsync(RunState.Succeeded, lower, repo: null),
            await SeedAsync(RunState.Failed, lower, repo: "Repo"),
            await SeedAsync(RunState.Succeeded, null),
            await SeedAsync(RunState.ReviewFailed, lower),
            await SeedAsync(RunState.Running, lower),
            await SeedAsync(RunState.Succeeded, lower.AddTicks(-1)),
            await SeedAsync(RunState.Succeeded, upper.AddTicks(1)),
        };
        var switched = await SeedAsync(RunState.Succeeded, lower);
        await factory.Store.AddExecutionAsync(switched.Id, "implement", "implement", "current");
        // Latest implement ROLE is authoritative, regardless of stage or whether it finished.
        await AddUnreadableExecutionAsync(switched, "CURRENT");
        foreach (var run in rejected) await AddUnreadableExecutionAsync(run, "current");
        var noImplement = await SeedAsync(RunState.Succeeded, lower);
        await AddUnreadableExecutionAsync(noImplement, "current", "IMPLEMENT");

        await ((IBenchStore)factory.Store).CreateBenchAsync(null, 1, "{}",
            [new BenchRunSpec("alpha", 1, "T", PbiSnapshot.Create("b"), "repo", "repository", "abc1234")]);
        var bench = (await factory.Store.ListRunsAsync()).Single(r => r.BenchId is not null);
        await factory.Store.SetRunStateAsync(bench.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(bench.Id, RunState.Succeeded);
        await SetFinishAsync(factory, bench.Id, lower);
        var benchExecution = await AddUnreadableExecutionAsync(bench, "current");

        var outputOwner = await factory.Store.AddExecutionAsync(success.Id, "other-stage", "implement", "current");
        await factory.Store.AddExecutionAsync(success.Id, "implement", "review", "other");
        await factory.Store.AppendOutputAsync(outputOwner.Id, "text", "not part of aggregates");
        await UpdateAsync(factory, "UPDATE output_events SET at = 'unreadable' WHERE execution_id = $id", outputOwner.Id, null);
        foreach (var run in new[] { failed, stopped, needs })
            await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "current");

        const string filter = "?repo=repo&model=current&since=2020-12-28&until=2021-01-11";
        var report = await ReadAsync(factory, filter);
        Assert.Equal(new ReliabilityOutcomesDto(4, 1, 1, 1, 1, 0, new(0.5, 1, 2, "runs", 0)), report.Total);
        Assert.Collection(report.Weeks,
            w => Assert.Equal(new ReliabilityWeekDto(2020, 53, new(2, 1, 1, 0, 0, 0, new(0.5, 1, 2, "runs", 0))), w),
            w => { Assert.Equal((2021, 1), (w.IsoYear, w.IsoWeek)); AssertEmpty(w.Outcomes); },
            w => Assert.Equal(new ReliabilityWeekDto(2021, 2, new(2, 0, 0, 1, 1, 0, new(null, 0, 0, "runs", 0))), w));
        Assert.Equal(4, report.Legacy.Total.Runs);
        Assert.Equal(new[] { 2, 2 }, report.Legacy.Weeks.Select(w => w.Figures.Runs));

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var selected = await reader.SelectReliabilityRunsAsync(new("repo", "current", new DateOnly(2020, 12, 28), new DateOnly(2021, 1, 11)));
        Assert.Equal(new[] { success.Id, failed.Id, stopped.Id, needs.Id }, selected.Select(r => r.Run.Id));

        await UpdateAsync(factory, "UPDATE executions SET started_at = $value WHERE id = $id", benchExecution.Id, lower.ToString("O"));
        var includingBench = await ReadAsync(factory, filter + "&includeBench=true");
        Assert.Equal(5, includingBench.Total.Runs);
        Assert.Equal(2, includingBench.Weeks[0].Outcomes.Succeeded);
        Assert.Equal(5, includingBench.Legacy.Total.Runs);

        async Task<Run> SeedAsync(RunState state, DateTimeOffset? finish, string? repo = "repo")
        {
            var run = await factory.SeedRunAsync(state, repo: repo);
            await SetFinishAsync(factory, run.Id, finish);
            return run;
        }

        // The rejected executions are readable by the selection SQL but fail materialization.
        // An eager detail scan would fail the real host request instead of returning these figures.
        async Task<AgentExecution> AddUnreadableExecutionAsync(Run run, string model, string role = "implement")
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, "other-stage", role, model);
            await UpdateAsync(factory, "UPDATE executions SET started_at = $value WHERE id = $id", execution.Id, "unreadable");
            return execution;
        }
    }

    [Fact]
    public async Task Open_bounds_use_the_matching_finishes_and_legacy_metrics_keep_their_unbounded_task_basis()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var done = await factory.SeedRunAsync(RunState.Succeeded, repo: "repo");
        var stopped = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var other = await factory.SeedRunAsync(RunState.Succeeded, repo: "other");
        var finish = new DateTimeOffset(2010, 1, 11, 12, 0, 0, TimeSpan.Zero);
        foreach (var (run, day) in new[] { (done, finish), (stopped, finish.AddDays(14)), (other, finish.AddYears(-1)) })
        {
            await SetFinishAsync(factory, run.Id, day);
            await UpdateAsync(factory, "UPDATE runs SET started_at = $value WHERE id = $id", run.Id, day.AddHours(-1).ToString("O"));
        }
        await factory.Store.AddTasksAsync(done.Id, 1,
            [new("Committed", "Done", ["AC1"], ["src"]), new("Started", "Not committed", ["AC2"], ["src"])]);
        await factory.Store.SetTaskDoneAsync(done.Id, 1, "sha", ["file"], 10, 2);
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 1, task: 1);
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 2, task: 2);
        await factory.Store.UpsertPrOutcomeAsync(new PrOutcome(done.Id, "completed", finish, finish.AddHours(2), true, null,
            null, null, null, false, finish.AddDays(1)));
        await factory.Store.AddInterventionAsync(stopped.Id, "stop");

        var unbounded = await ReadAsync(factory, "?repo=repo");
        Assert.Null(unbounded.Query.Since);
        Assert.Null(unbounded.Query.Until);
        Assert.Equal(new[] { 2, 3, 4 }, unbounded.Weeks.Select(w => w.IsoWeek));
        Assert.Equal(new[] { 1, 0, 1 }, unbounded.Weeks.Select(w => w.Outcomes.Runs));
        var lowerOnly = await ReadAsync(factory, "?repo=repo&since=2010-01-04");
        Assert.Equal(new[] { 1, 2, 3, 4 }, lowerOnly.Weeks.Select(w => w.IsoWeek));
        var upperOnly = await ReadAsync(factory, "?repo=repo&until=2010-02-01");
        Assert.Equal(new[] { 2, 3, 4, 5 }, upperOnly.Weeks.Select(w => w.IsoWeek));
        Assert.Equal(unbounded.Total, lowerOnly.Total);
        Assert.Equal(unbounded.Total, upperOnly.Total);

        var legacy = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics?repo=repo");
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(unbounded.Legacy));
        Assert.Equal(2, unbounded.Legacy.Total.Runs);
        Assert.Equal(new FigureDto(1, 1, 0), unbounded.Legacy.Total.FirstPassYield);
        Assert.Equal(new FigureDto(1, 1, 0), unbounded.Legacy.Total.AttemptsPerCommittedTask);
        Assert.Null(unbounded.Legacy.Total.CostPerSucceededRun.Value);
        Assert.Equal(1, unbounded.Legacy.Total.PrCompleted);
        Assert.Equal(3600d, unbounded.Legacy.Total.ActiveTimeMedianSeconds.Value);
        Assert.Equal(0.5, unbounded.Legacy.Total.InterventionsPerRun.Value);
    }

    private static void AssertEmpty(ReliabilityOutcomesDto outcomes) =>
        Assert.Equal(new ReliabilityOutcomesDto(0, 0, 0, 0, 0, 0, new(null, 0, 0, "runs", 0)), outcomes);

    internal static async Task<ReliabilityReportDto> ReadAsync(TestFactory factory, string filter = "") =>
        (await factory.Http.GetFromJsonAsync<ReliabilityReportDto>(PathToReport + filter))!;

    internal static Task SetFinishAsync(TestFactory factory, long runId, DateTimeOffset? finish) =>
        UpdateAsync(factory, "UPDATE runs SET finished_at = $value WHERE id = $id", runId, finish?.ToString("O", CultureInfo.InvariantCulture));

    private static async Task UpdateAsync(TestFactory factory, string sql, long id, string? value)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(factory.Directory, "factory.db"), Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id);
        if (sql.Contains("$value", StringComparison.Ordinal)) cmd.Parameters.AddWithValue("$value", (object?)value ?? DBNull.Value);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }
}
