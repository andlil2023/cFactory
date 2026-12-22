using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Dashboard.Components.Pages;
using CFactory.Host;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

public sealed class ReliabilityReportTests
{
    private const string PathToReport = "/api/metrics/reliability";
    // These renders wait on real HTTP or SignalR. Allow the request and a subsequent
    // render on a loaded runner rather than using bUnit's component-test default.
    private static readonly TimeSpan NetworkRenderTimeout = TimeSpan.FromSeconds(20);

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
        Assert.All(bounded.Weeks, w =>
        {
            AssertEmpty(w.Outcomes);
            AssertEmptyTaskMetrics(w.TaskMetrics);
        });
        AssertEmpty(bounded.Total);
        AssertEmptyTaskMetrics(bounded.TaskMetrics);
        Assert.Empty(bounded.Rejections.BySourceAndReason);
        Assert.Empty(bounded.Rejections.ExecutionOnlyByState);
        Assert.Empty(bounded.Rejections.AmbiguousFeedbackByState);
        Assert.Equal(new ReliabilityRepairMetricsDto(0, 0, 0, 0, 0, 0, 0, 0), bounded.RepairProgress);
        Assert.Null(bounded.RepairProgress.FirstRepairResolutionRate);
        Assert.Empty(bounded.FirstRepairCoverage.Cases);
        Assert.Empty(bounded.FirstRepairCoverage.ExcludedHistoriesByReason);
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
            w =>
            {
                Assert.Equal((2020, 53), (w.IsoYear, w.IsoWeek));
                Assert.Equal(new ReliabilityOutcomesDto(2, 1, 1, 0, 0, 0, new(0.5, 1, 2, "runs", 0)), w.Outcomes);
            },
            w => { Assert.Equal((2021, 1), (w.IsoYear, w.IsoWeek)); AssertEmpty(w.Outcomes); },
            w =>
            {
                Assert.Equal((2021, 2), (w.IsoYear, w.IsoWeek));
                Assert.Equal(new ReliabilityOutcomesDto(2, 0, 0, 1, 1, 0, new(null, 0, 0, "runs", 0)), w.Outcomes);
            });
        Assert.Equal(4, report.Legacy.Total.Runs);
        Assert.Equal(new[] { 2, 2 }, report.Legacy.Weeks.Select(w => w.Figures.Runs));

        var cases = await ReadCasesAsync(factory, filter + "&figure=Runs");
        Assert.Equal(report.Total.Runs, cases.TotalCases);
        Assert.Equal(new[] { success.Id, failed.Id, stopped.Id, needs.Id }.Select(id => new ReliabilityCaseTarget(id, null)),
            cases.Cases.Select(c => c.Target));
        Assert.Equal(report.Query, cases.Query.Filter);
        var successBasis = await ReadCasesAsync(factory, filter + "&figure=SuccessRate&basis=Denominator&isoYear=2020&isoWeek=53");
        Assert.Equal(new[] { success.Id, failed.Id }, successBasis.Cases.Select(c => c.Target.RunId));
        Assert.Equal(report.Weeks[0].Outcomes.SuccessRate.Denominator, successBasis.TotalCases);
        Assert.Equal(success.Id, Assert.Single((await ReadCasesAsync(factory, filter + "&figure=SuccessRate&basis=Numerator")).Cases).Target.RunId);
        Assert.Empty((await ReadCasesAsync(factory, filter + "&figure=Runs&isoYear=2021&isoWeek=1")).Cases);
        foreach (var (figure, id) in new[]
        {
            (ReliabilityFigure.Succeeded, success.Id), (ReliabilityFigure.Failed, failed.Id),
            (ReliabilityFigure.Stopped, stopped.Id), (ReliabilityFigure.NeedsClarification, needs.Id),
        })
            Assert.Equal(new ReliabilityCaseTarget(id, null), Assert.Single((await ReadCasesAsync(factory, filter + $"&figure={figure}")).Cases).Target);

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var selected = await reader.SelectReliabilityRunsAsync(new("repo", "current", new DateOnly(2020, 12, 28), new DateOnly(2021, 1, 11)));
        Assert.Equal(new[] { success.Id, failed.Id, stopped.Id, needs.Id }, selected.Select(r => r.Run.Id));

        await UpdateAsync(factory, "UPDATE executions SET started_at = $value WHERE id = $id", benchExecution.Id, lower.ToString("O"));
        var includingBench = await ReadAsync(factory, filter + "&includeBench=true");
        Assert.Equal(5, includingBench.Total.Runs);
        Assert.Equal(2, includingBench.Weeks[0].Outcomes.Succeeded);
        Assert.Equal(5, includingBench.Legacy.Total.Runs);
        Assert.Equal(bench.Id, (await ReadCasesAsync(factory, filter + "&figure=Runs&includeBench=true")).Cases.Last().Target.RunId);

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
            [new("First pass", "Done", ["AC1"], ["src"]), new("Second pass", "Done", ["AC2"], ["src"]),
             new("Started", "Not committed", ["AC3"], ["src"]), new("Planned only", "Never started", ["AC4"], ["src"])]);
        await factory.Store.SetTaskDoneAsync(done.Id, 1, "sha", ["file"], 10, 2);
        await factory.Store.SetTaskDoneAsync(done.Id, 2, "sha2", ["file"], 4, 1);
        // The legacy rates classify by Done state even when a task has no commit SHA.
        await UpdateAsync(factory, "UPDATE tasks SET commit_sha = $value WHERE run_id = $id AND number = 2", done.Id, null);
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 1, task: 1);
        // The legacy measure uses max attempt by role, even outside the outer implement stage.
        await factory.Store.AddExecutionAsync(done.Id, "implement-repair", "implement", "m", attempt: 2, task: 2);
        var limited = await factory.Store.AddExecutionAsync(done.Id, "implement-repair", "implement", "m", attempt: 3, task: 2);
        await factory.Store.FinishExecutionAsync(limited.Id, ExecutionState.Limited, 0, 0, null);
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 2, task: 3);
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
        Assert.Equal(new FigureDto(0.5, 1, 0), unbounded.Legacy.Total.FirstPassYield);
        Assert.Equal(new FigureDto(1.5, 1, 0), unbounded.Legacy.Total.AttemptsPerCommittedTask);
        AssertRates(unbounded.TaskMetrics.AllStartedTasks, new(1, 2, 2, "started tasks", 0), new(null, 0, 0, "started tasks", 2));
        Assert.Null(unbounded.Legacy.Total.CostPerSucceededRun.Value);
        Assert.Equal(1, unbounded.Legacy.Total.PrCompleted);
        Assert.Equal(3600d, unbounded.Legacy.Total.ActiveTimeMedianSeconds.Value);
        Assert.Equal(0.5, unbounded.Legacy.Total.InterventionsPerRun.Value);

        // Render the actual dispatched legacy figures: one observed run contributed two committed tasks.
        using (var context = new BunitContext())
        {
            ReliabilityCaseQuery? selectedCase = null;
            var cut = context.Render<LegacyMetrics>(p => p.Add(c => c.Metrics, unbounded.Legacy)
                .Add(c => c.Open, (ValueTuple<ReliabilityCaseQuery, string> selection) => { selectedCase = selection.Item1; }));
            var total = cut.FindAll(".totals-table tbody tr").Single(row => row.QuerySelector("td")?.TextContent == "First-pass yield");
            Assert.Equal("1 / 2 committed tasks", total.QuerySelector(".legacy-rate-terms")!.TextContent.Trim());
            Assert.Contains("based on 1", total.QuerySelector(".legacy-coverage")!.TextContent);
            var firstWeek = cut.FindAll(".weeks-table tbody tr")[0];
            Assert.Equal("1 / 2 committed tasks", firstWeek.QuerySelector("td:nth-child(5) .legacy-rate-terms")!.TextContent.Trim());
            Assert.Equal("3 / 2 committed tasks", firstWeek.QuerySelector("td:nth-child(6) .legacy-rate-terms")!.TextContent.Trim());
            Assert.Equal("1 / 1 decided PRs", firstWeek.QuerySelector(".pr-yield .legacy-rate-terms")!.TextContent.Trim());

            await cut.InvokeAsync(() =>
            {
                var cost = cut.FindAll(".weeks-table tbody tr")[1].QuerySelector(".week-cost")!;
                Assert.Equal("-", cost.QuerySelector("button")!.TextContent);
                var observed = cost.QuerySelector("button[aria-label*='observed coverage']")!;
                Assert.Equal("1", observed.TextContent);
                observed.Click();
            });
            Assert.Equal(new ReliabilityCaseQuery(unbounded.Query, ReliabilityFigure.LegacyCostPerSucceededRun,
                ReliabilityBasis.Observed, 2010, 4), selectedCase);
            var contributors = await ReadCasesAsync(factory, "?repo=repo&figure=LegacyCostPerSucceededRun&basis=Observed&isoYear=2010&isoWeek=4");
            Assert.Equal(new ReliabilityCaseTarget(stopped.Id, null), Assert.Single(contributors.Cases).Target);

            // EventCallback can re-render the fragment. Find the button in the current DOM on the renderer dispatcher.
            await cut.InvokeAsync(() =>
            {
                var unknown = cut.FindAll(".weeks-table tbody tr")[0]
                    .QuerySelector(".week-cost button[aria-label*='unknown coverage']")!;
                Assert.Equal("(1 unknown)", unknown.TextContent);
                unknown.Click();
            });
            Assert.Equal(new ReliabilityCaseQuery(unbounded.Query, ReliabilityFigure.LegacyCostPerSucceededRun,
                ReliabilityBasis.Unknown, 2010, 2), selectedCase);
        }

        foreach (var (figure, basis, expectedIds) in new (ReliabilityFigure, ReliabilityBasis, long[])[]
        {
            (ReliabilityFigure.LegacyFirstPassYield, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyAttemptsPerCommittedTask, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyCostPerSucceededRun, ReliabilityBasis.Observed, [stopped.Id]),
            (ReliabilityFigure.LegacyCostPerSucceededRun, ReliabilityBasis.Unknown, [done.Id]),
            (ReliabilityFigure.LegacyTokensPerSucceededRun, ReliabilityBasis.Unknown, [done.Id]),
            (ReliabilityFigure.LegacyCostPer100ChangedLines, ReliabilityBasis.Observed, [stopped.Id]),
            (ReliabilityFigure.LegacyPrYield, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyPrCompleted, ReliabilityBasis.All, [done.Id]),
            (ReliabilityFigure.LegacyMergedAsIs, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyHumanLinesShare, ReliabilityBasis.Unknown, [done.Id]),
            (ReliabilityFigure.LegacyTimeToMerge, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyPossibleRevert, ReliabilityBasis.Unknown, [done.Id]),
            (ReliabilityFigure.LegacyActiveTime, ReliabilityBasis.Observed, [done.Id]),
            (ReliabilityFigure.LegacyInterventionsPerRun, ReliabilityBasis.Observed, [done.Id, stopped.Id]),
            (ReliabilityFigure.LegacyRunsWithoutIntervention, ReliabilityBasis.Observed, [done.Id]),
        })
        {
            var cases = await ReadCasesAsync(factory, $"?repo=repo&figure={figure}&basis={basis}");
            Assert.Equal(expectedIds.Select(id => new ReliabilityCaseTarget(id, null)), cases.Cases.Select(c => c.Target));
        }

        // A run with one known and one unknown committed task is left out as a whole.
        await factory.Store.AddTasksAsync(stopped.Id, 1,
            [new("Known", "Done", [], []), new("Unknown", "Done", [], [])]);
        await factory.Store.SetTaskDoneAsync(stopped.Id, 1, "sha3", ["file"], 1, 0);
        await factory.Store.SetTaskDoneAsync(stopped.Id, 2, "sha4", ["file"], 1, 0);
        await factory.Store.AddExecutionAsync(stopped.Id, "implement", "implement", "m", attempt: 1, task: 1);
        var partial = (await ReadAsync(factory, "?repo=repo")).Legacy.Total;
        Assert.Equal(new FigureDto(0.5, 1, 1), partial.FirstPassYield);
        Assert.Equal(new FigureDto(1.5, 1, 1), partial.AttemptsPerCommittedTask);

        foreach (var figure in new[] { ReliabilityFigure.LegacyFirstPassYield, ReliabilityFigure.LegacyAttemptsPerCommittedTask })
        {
            var query = $"?repo=repo&figure={figure}";
            ReliabilityCaseTarget[] expected = [new(done.Id, 1), new(done.Id, 2)];
            foreach (var suffix in new[] { "", "&basis=Denominator" })
            {
                var values = await ReadCasesAsync(factory, query + suffix);
                Assert.Equal(2, values.TotalCases);
                Assert.Equal(expected, values.Cases.Select(c => c.Target));
                Assert.Equal(new int?[] { 1, null }, values.Cases.Select(c => c.Attempts));
                Assert.Equal(new int?[] { 1, null }, values.Cases.Select(c => c.ObservedAttempts));
                Assert.Equal(new int?[] { 1, 2 }, values.Cases.Select(c => c.LegacyAttemptContribution));
            }
            var numerator = await ReadCasesAsync(factory, query + "&basis=Numerator");
            if (figure == ReliabilityFigure.LegacyFirstPassYield)
                Assert.Equal(new ReliabilityCaseTarget(done.Id, 1), Assert.Single(numerator.Cases).Target);
            else
            {
                Assert.Equal(expected, numerator.Cases.Select(c => c.Target));
                Assert.Equal(3, numerator.Cases.Sum(c => c.LegacyAttemptContribution));
            }
            var coverage = Assert.Single((await ReadCasesAsync(factory, query + "&basis=Unknown")).Cases);
            Assert.Equal(new ReliabilityCaseTarget(stopped.Id, null), coverage.Target);
            Assert.Null(coverage.LegacyAttemptContribution);
        }

        // Task 1 has outer attempts {1, 2}; task 2 has only {3}. Default order must use the
        // distinct outer counts, not the legacy maximum, which would place task 2 first.
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 2, task: 1);
        await factory.Store.AddExecutionAsync(done.Id, "implement", "implement", "m", attempt: 3, task: 2);
        var sparse = await ReadCasesAsync(factory, "?repo=repo&figure=LegacyAttemptsPerCommittedTask&basis=Numerator");
        Assert.Equal(new ReliabilityCaseTarget[] { new(done.Id, 1), new(done.Id, 2) }, sparse.Cases.Select(c => c.Target));
        Assert.Equal(new int?[] { 2, 1 }, sparse.Cases.Select(c => c.Attempts));
        Assert.Equal(new int?[] { 2, 1 }, sparse.Cases.Select(c => c.ObservedAttempts));
        Assert.Equal(new int?[] { 2, 3 }, sparse.Cases.Select(c => c.LegacyAttemptContribution));
        var sparseLegacy = (await ReadAsync(factory, "?repo=repo")).Legacy.Total;
        Assert.Equal(new FigureDto(2.5, 1, 1), sparseLegacy.AttemptsPerCommittedTask);

        foreach (var (run, status, figure) in new[]
        {
            (stopped, "active", ReliabilityFigure.LegacyPrActive), (other, "abandoned", ReliabilityFigure.LegacyPrAbandoned),
        })
        {
            await factory.Store.UpsertPrOutcomeAsync(new PrOutcome(run.Id, status, finish, null, null, null, null, null, null, false, finish));
            var cases = await ReadCasesAsync(factory, $"?figure={figure}");
            Assert.Equal(new ReliabilityCaseTarget(run.Id, null), Assert.Single(cases.Cases).Target);
        }
    }

    [Fact]
    public async Task First_attempt_acceptance_uses_persisted_task_verdicts_not_repairs_or_panel_passes()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var a = await factory.SeedRunAsync(RunState.Succeeded, repo: "repo");
        var b = await factory.SeedRunAsync(RunState.Succeeded, repo: "repo");
        var c = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        foreach (var run in new[] { a, b, c })
        {
            await SetFinishAsync(factory, run.Id, run.Id == c.Id ? finish.AddDays(7) : finish);
            await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
            await RunExecutionAsync(run, "implement", "implement", 1, run.Id == a.Id ? ExecutionState.Succeeded
                : run.Id == b.Id ? ExecutionState.Failed : ExecutionState.Stopped);
        }
        await RunExecutionAsync(a, "implement-repair", "implement", 1, ExecutionState.Succeeded);
        await RunExecutionAsync(a, "implement-repair", "implement", 1, ExecutionState.Succeeded);
        await AddVerdictAsync(a, 1, true);
        var rejected = await AddVerdictAsync(b, 1, false);
        await RunExecutionAsync(b, "implement", "implement", 2, ExecutionState.Succeeded);
        await AddVerdictAsync(b, 2, true);
        // A successful review-agent execution (including an unreadable verdict and rerun) is not a verdict.
        await RunExecutionAsync(c, "review", "review", 1, ExecutionState.Succeeded);
        await RunExecutionAsync(c, "review", "review", 1, ExecutionState.Succeeded);
        await factory.Store.SetTaskStateAsync(c.Id, 1, TaskState.Stopped);

        var baseline = await ReadAsync(factory, "?repo=repo&model=m");
        AssertRates(baseline.TaskMetrics.AllStartedTasks, new(4d / 3, 4, 3, "started tasks", 0), new(0.5, 1, 2, "started tasks", 1));
        Assert.Collection(baseline.Weeks,
            w => AssertRates(w.TaskMetrics.AllStartedTasks, new(1.5, 3, 2, "started tasks", 0), new(0.5, 1, 2, "started tasks", 0)),
            w =>
            {
                Assert.Equal(1, w.Outcomes.Stopped);
                AssertRates(w.TaskMetrics.AllStartedTasks, new(1, 1, 1, "started tasks", 0), new(null, 0, 0, "started tasks", 1));
            });

        var panel = await RunExecutionAsync(c, "review-panel", "review", 1, ExecutionState.Succeeded);
        var panelId = await factory.Store.AddReviewAsync(c.Id, new Review(1, panel.Id, true, "Panel pass", [], [], Task: 1)
            { Reviewer = "acceptance", Round = 1, Status = ReviewStatus.Pass });
        var afterPanel = await ReadAsync(factory);
        Assert.Equal(baseline.TaskMetrics, afterPanel.TaskMetrics);
        Assert.Equal(baseline.Weeks[1].TaskMetrics, afterPanel.Weeks[1].TaskMetrics);
        var stoppedWeek = await ReadAsync(factory, "?since=2021-01-11&until=2021-01-11");
        Assert.Equal(afterPanel.Weeks[1].TaskMetrics, stoppedWeek.TaskMetrics);
        Assert.Equal(1, stoppedWeek.Total.Stopped);

        var duplicate = await AddVerdictAsync(a, 1, true);
        Assert.Equal(baseline.TaskMetrics, (await ReadAsync(factory)).TaskMetrics);

        const string acceptance = "?repo=repo&model=m&figure=FirstAttemptReviewAcceptance";
        var positive = await ReadCasesAsync(factory, acceptance + "&basis=Numerator");
        Assert.Equal(new ReliabilityCaseTarget(a.Id, 1), Assert.Single(positive.Cases).Target);
        var known = await ReadCasesAsync(factory, acceptance + "&basis=Denominator");
        Assert.Equal(new[] { new ReliabilityCaseTarget(b.Id, 1), new ReliabilityCaseTarget(a.Id, 1) },
            known.Cases.Select(row => row.Target));
        var noVerdict = await ReadCasesAsync(factory, acceptance + "&basis=Unknown");
        Assert.Equal(new ReliabilityCaseTarget(c.Id, 1), Assert.Single(noVerdict.Cases).Target);

        // A non-Boolean stored value cannot be discarded or coerced to match the valid approval.
        const string setApproval = "UPDATE reviews SET approved = $value WHERE id = $id";
        await UpdateAsync(factory, setApproval, duplicate, "2");
        var unreadable = await ReadAsync(factory);
        AssertRates(unreadable.TaskMetrics.AllStartedTasks, new(4d / 3, 4, 3, "started tasks", 0), new(0, 0, 1, "started tasks", 2));

        await UpdateAsync(factory, setApproval, duplicate, "1");
        const string setStatus = "UPDATE reviews SET status = $value WHERE id = $id";
        await UpdateAsync(factory, setStatus, duplicate, "Unreadable");
        var unreadableStatus = await ReadAsync(factory);
        AssertRates(unreadableStatus.TaskMetrics.AllStartedTasks, new(4d / 3, 4, 3, "started tasks", 0), new(0, 0, 1, "started tasks", 2));
        AssertRates(unreadableStatus.Weeks[0].TaskMetrics.AllStartedTasks, new(1.5, 3, 2, "started tasks", 0), new(0, 0, 1, "started tasks", 1));

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var stopped = (await reader.SelectReliabilityRunsAsync(new())).Single(r => r.Run.Id == c.Id);
        var panelReview = Assert.Single((await reader.LoadReliabilityMetricsAsync(stopped)).Legacy.PanelReviews);
        Assert.Equal(panelId, panelReview.Id);
        Assert.Equal(ReviewStatus.Pass, panelReview.Status);

        await UpdateAsync(factory, setStatus, duplicate, "Fail");
        await UpdateAsync(factory, setStatus, rejected, "Pass");
        var mismatched = await ReadAsync(factory);
        Assert.Equal(new ReliabilityRateDto(null, 0, 0, "started tasks", 3), mismatched.TaskMetrics.AllStartedTasks.FirstAttemptReviewAcceptance);
        Assert.Empty((await ReadCasesAsync(factory, acceptance + "&basis=Denominator")).Cases);
        Assert.Equal(new[] { b.Id, a.Id, c.Id }, (await ReadCasesAsync(factory, acceptance + "&basis=Unknown")).Cases.Select(row => row.Target.RunId));
        await AssertTimelineVerdictAsync(a.Id, duplicate, null);
        await AssertTimelineVerdictAsync(b.Id, rejected, null);

        await UpdateAsync(factory, setStatus, duplicate, "Pass");
        await UpdateAsync(factory, setStatus, rejected, "Fail");
        Assert.Equal(baseline.TaskMetrics, (await ReadAsync(factory)).TaskMetrics);
        Assert.Equal(new[] { b.Id, a.Id }, (await ReadCasesAsync(factory, acceptance + "&basis=Denominator")).Cases.Select(row => row.Target.RunId));
        await AssertTimelineVerdictAsync(a.Id, duplicate, "approved");
        await AssertTimelineVerdictAsync(b.Id, rejected, "rejected");
        await UpdateAsync(factory, setStatus, duplicate, null);
        await UpdateAsync(factory, setStatus, rejected, null);
        await AssertTimelineVerdictAsync(a.Id, duplicate, "approved");
        await AssertTimelineVerdictAsync(b.Id, rejected, "rejected");
        await AddVerdictAsync(a, 1, false);
        var conflict = await ReadAsync(factory);
        AssertRates(conflict.TaskMetrics.AllStartedTasks, new(4d / 3, 4, 3, "started tasks", 0), new(0, 0, 1, "started tasks", 2));
        var unknown = await ReadCasesAsync(factory, acceptance + "&basis=Unknown");
        Assert.Equal(new[] { new ReliabilityCaseTarget(a.Id, 1), new ReliabilityCaseTarget(c.Id, 1) }, unknown.Cases.Select(row => row.Target));
        Assert.Equal(conflict.TaskMetrics.AllStartedTasks.FirstAttemptReviewAcceptance.Unknown, unknown.TotalCases);
        Assert.Equal(new ReliabilityCaseTarget(b.Id, 1), Assert.Single((await ReadCasesAsync(factory, acceptance + "&basis=Denominator")).Cases).Target);
        Assert.Empty((await ReadCasesAsync(factory, acceptance + "&basis=Numerator")).Cases);
        Assert.Equal(a.Id, Assert.Single((await ReadCasesAsync(factory, acceptance + "&basis=Unknown&isoYear=2021&isoWeek=1")).Cases).Target.RunId);
        var attempts = await ReadCasesAsync(factory, "?figure=AttemptsPerStartedTask&basis=Numerator");
        Assert.Equal(conflict.TaskMetrics.AllStartedTasks.AttemptsPerStartedTask.Numerator, attempts.Cases.Sum(row => row.ObservedAttempts));
        Assert.Equal(new[] { b.Id, a.Id, c.Id }, attempts.Cases.Select(row => row.Target.RunId));

        async Task AssertTimelineVerdictAsync(long runId, long reviewId, string? expected)
        {
            var timeline = Assert.IsType<TaskTimelineDto>(await factory.Http.GetFromJsonAsync<TaskTimelineDto>(
                $"/api/runs/{runId}/tasks/1/timeline"));
            var review = Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.Review && e.Id == reviewId);
            Assert.Equal(expected, Assert.IsType<TaskTimelineReviewDto>(review.Review).Verdict);
        }

        async Task<AgentExecution> RunExecutionAsync(Run run, string stage, string role, int attempt, ExecutionState state)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, stage, role, "m", attempt, task: 1);
            return await factory.Store.FinishExecutionAsync(execution.Id, state, 0, 0, null);
        }

        async Task<long> AddVerdictAsync(Run run, int attempt, bool approved)
        {
            var review = await RunExecutionAsync(run, "review", "review", attempt, ExecutionState.Succeeded);
            return await factory.Store.AddReviewAsync(run.Id, new Review(attempt, review.Id, approved, "Task verdict", [], [], Task: 1));
        }
    }

    [Fact]
    public async Task Attempts_count_distinct_outer_identities_and_keep_incomplete_and_unattributable_evidence_separate()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        await SetFinishAsync(factory, run.Id, new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero));
        await factory.Store.AddTasksAsync(run.Id, 1, [new("Shared title", "Original", [], []), new("Planned only", "Never started", [], [])]);
        await factory.Store.SetTaskStateAsync(run.Id, 1, TaskState.Replaced);
        await factory.Store.AddTasksAsync(run.Id, 2,
            [new("Shared title", "Replacement", [], []), new("Fix", "Final review fix", [], [], FixRound: 2), new("Incomplete", "No positive identity", [], [])]);
        await AddOuterAsync(1, 1, ExecutionState.Failed);
        await AddOuterAsync(1, 1, ExecutionState.Failed);
        await AddOuterAsync(1, 3, ExecutionState.Limited);
        // A legacy inner row without a matching outer identity must not add another attempt.
        await factory.Store.AddExecutionAsync(run.Id, "implement-repair", "implement", "m", 2, task: 1);
        await AddOuterAsync(3, 0, ExecutionState.Failed);
        await AddOuterAsync(3, -1, ExecutionState.Failed);
        await AddOuterAsync(3, 2, ExecutionState.Succeeded);
        await AddOuterAsync(4, 1, ExecutionState.Succeeded);
        await AddOuterAsync(5, -1, ExecutionState.Stopped);
        await AddOuterAsync(null, 1, ExecutionState.Failed);
        await AddOuterAsync(null, 1, ExecutionState.Failed);
        await AddOuterAsync(0, 1, ExecutionState.Failed);
        await AddOuterAsync(99, 1, ExecutionState.Failed);
        await factory.Store.AddExecutionAsync(run.Id, "retry", "factory", "", 6, task: 1);
        await factory.Store.AddExecutionAsync(run.Id, "replan", "investigate", "m", 7, task: 1);
        await factory.Store.AddFeedbackAsync(run.Id, "implement",
            AttemptFeedback.Create(3, "task-review-handoff", "incomplete-handoff", "Correction required", "", []), task: 1);
        // A review alone cannot start a planned task. Taskless reviews cannot be assigned to started tasks.
        var review = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 1, task: 2);
        await factory.Store.AddReviewAsync(run.Id, new Review(1, review.Id, true, "Planned only", [], [], Task: 2));
        await factory.Store.AddReviewAsync(run.Id, new Review(1, review.Id, true, "Taskless", [], []));
        var fixReview = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 1, task: 4);
        await factory.Store.AddReviewAsync(run.Id, new Review(1, fixReview.Id, true, "Fix approved", [], [], Task: 4));

        var report = await ReadAsync(factory);
        AssertRates(report.TaskMetrics.AllStartedTasks, new(null, 4, 4, "started tasks", 2), new(1, 1, 1, "started tasks", 3));
        AssertRates(report.TaskMetrics.FinalReviewFixTasks, new(1, 1, 1, "started tasks", 0), new(1, 1, 1, "started tasks", 0));
        Assert.Equal(4, report.TaskMetrics.UnattributableExecutionRows);
        Assert.Equal(report.TaskMetrics, Assert.Single(report.Weeks).TaskMetrics);

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var selected = Assert.Single(await reader.SelectReliabilityRunsAsync(new()));
        var tasks = ReliabilityTaskObservations.Project(await reader.LoadReliabilityMetricsAsync(selected)).StartedTasks;
        Assert.All(tasks, task => Assert.Equal(run.Id, task.RunId));
        Assert.Equal(new[] { 1, 3, 4, 5 }, tasks.Select(t => t.Number).Order());
        Assert.Equal(TaskState.Replaced, tasks.Single(t => t.Number == 1).State);
        Assert.Equal(2, tasks.Single(t => t.Number == 1).ObservedAttempts);
        Assert.Equal(2, tasks.Single(t => t.Number == 4).FixRound);
        Assert.Equal(0, tasks.Single(t => t.Number == 5).ObservedAttempts);

        const string attemptsFilter = "?figure=AttemptsPerStartedTask";
        var unknown = await ReadCasesAsync(factory, attemptsFilter + "&basis=Unknown");
        Assert.Equal(new[] { 3, 5 }, unknown.Cases.Select(c => c.Target.TaskNumber!.Value));
        Assert.Equal(new[] { 1, 0 }, unknown.Cases.Select(c => c.ObservedAttempts!.Value));
        Assert.All(unknown.Cases, row => Assert.Null(row.Attempts));
        var knownAndUnknown = await ReadCasesAsync(factory, attemptsFilter + "&basis=Denominator");
        Assert.Equal(new[] { 1, 4, 3, 5 }, knownAndUnknown.Cases.Select(c => c.Target.TaskNumber!.Value));
        Assert.Equal(2, Assert.Single((await ReadCasesAsync(factory, attemptsFilter + "&finalReviewFixOnly=true")).Cases).FixRound);
        var unattributable = await ReadCasesAsync(factory, "?figure=UnattributableExecutionRows");
        Assert.Equal(report.TaskMetrics.UnattributableExecutionRows, unattributable.TotalCases);
        Assert.All(unattributable.Cases, row =>
        {
            Assert.Equal(new ReliabilityCaseTarget(run.Id, null), row.Target);
            Assert.Equal(ReliabilityEvidenceKind.Execution, row.Evidence!.Kind);
        });
        Assert.Equal(4, unattributable.Cases.Select(row => row.Evidence!.Id).Distinct().Count());

        async Task AddOuterAsync(int? task, int attempt, ExecutionState state)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt, task);
            await factory.Store.FinishExecutionAsync(execution.Id, state, 0, 0, null);
        }
    }

    [Fact]
    public async Task Fractional_outer_execution_identities_are_not_truncated_to_numbered_tasks_or_attempts()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        await SetFinishAsync(factory, run.Id, new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero));
        await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        var invalidAttempt = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 1, task: 1);
        var invalidTask = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 2, task: 1);
        await factory.Store.FinishExecutionAsync(invalidTask.Id, ExecutionState.Failed, 0, 0, "Failed");
        await factory.Store.AddFeedbackAsync(run.Id, "implement",
            AttemptFeedback.Create(1, "build", "exit-code", "Build rejected", "", []), task: 1);
        var feedbackId = Assert.Single(await ReadFeedbackIdsAsync(factory, run.Id));
        // Noninteger numeric literals remain REAL in these SQLite INTEGER-affinity columns.
        await UpdateAsync(factory, "UPDATE attempt_feedback SET task = 1.5 WHERE id = $id", feedbackId, null);
        await UpdateAsync(factory, "UPDATE executions SET attempt = 1.5 WHERE id = $id", invalidAttempt.Id, null);
        await UpdateAsync(factory, "UPDATE executions SET task = 1.5 WHERE id = $id", invalidTask.Id, null);

        var report = await ReadAsync(factory);
        AssertRates(report.TaskMetrics.AllStartedTasks, new(null, 0, 1, "started tasks", 1), new(null, 0, 0, "started tasks", 1));
        Assert.Equal(1, report.TaskMetrics.UnattributableExecutionRows);
        Assert.Equal(report.TaskMetrics, Assert.Single(report.Weeks).TaskMetrics);
        foreach (var (figure, kind, id) in new[]
        {
            (ReliabilityFigure.UnattributableExecutionRows, ReliabilityEvidenceKind.Execution, invalidTask.Id),
            (ReliabilityFigure.ExecutionOnlyIncidents, ReliabilityEvidenceKind.Execution, invalidTask.Id),
            (ReliabilityFigure.FeedbackEvents, ReliabilityEvidenceKind.Feedback, feedbackId),
        })
        {
            var row = Assert.Single((await ReadCasesAsync(factory, $"?figure={figure}")).Cases);
            Assert.Equal(new ReliabilityCaseTarget(run.Id, null), row.Target);
            Assert.Equal(new ReliabilityEvidenceRef(kind, id), row.Evidence);
        }
        await UpdateAsync(factory, "UPDATE tasks SET number = 1.5 WHERE run_id = $id AND number = 1", run.Id, null);
        var after = await ReadAsync(factory);
        Assert.Equal(2, after.TaskMetrics.UnattributableExecutionRows);
        Assert.Empty((await ReadCasesAsync(factory, "?figure=AttemptsPerStartedTask")).Cases);
    }

    [Fact]
    public async Task Rejection_events_keep_raw_causes_and_ids_without_counting_executions_as_rejections()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var recovered = await factory.SeedRunAsync(RunState.Succeeded, repo: "repo");
        var failed = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var excluded = await factory.SeedRunAsync(RunState.Failed, repo: "other");
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        foreach (var run in new[] { recovered, failed, excluded })
            await SetFinishAsync(factory, run.Id, finish);
        await factory.Store.AddTasksAsync(recovered.Id, 1, [new("Task", "Description", [], [])]);
        var firstRejected = await FailedExecutionAsync(recovered, "implement", "implement", 1, task: 1);
        var review = await factory.Store.AddExecutionAsync(recovered.Id, "review", "review", "m", attempt: 1, task: 1);
        await factory.Store.FinishExecutionAsync(review.Id, ExecutionState.Succeeded, 0, 0, null);
        await factory.Store.AddReviewAsync(recovered.Id, new Review(1, review.Id, false, "Review rejected", [], [], Task: 1));
        var verification = AttemptFeedback.Create(1, "build", "exit-code", "Build rejected", "", []);
        await factory.Store.AddFeedbackAsync(recovered.Id, "implement", verification, task: 1);
        await factory.Store.AddFeedbackAsync(recovered.Id, "implement",
            AttemptFeedback.Create(1, "review", "review-rejected", "Review rejected", "", []) with { ReviewExecutionId = review.Id }, task: 1);
        var secondRejected = await FailedExecutionAsync(recovered, "implement", "implement", 2, task: 1);
        await factory.Store.AddFeedbackAsync(recovered.Id, "implement",
            AttemptFeedback.Create(2, "implement", "no-changes", "No changes", "", []), task: 1);
        // Same stage and attempt number on another run must not borrow the recovered run's feedback.
        await factory.Store.AddTasksAsync(failed.Id, 1, [new("Task", "Description", [], [])]);
        var incident = await FailedExecutionAsync(failed, "implement", "implement", 1, task: 1);
        await factory.Store.AddFeedbackAsync(excluded.Id, "implement",
            AttemptFeedback.Create(1, "elsewhere", "timeout", "Outside the filter", "", []));

        const string filter = "?repo=repo&since=2021-01-04&until=2021-01-04";
        var report = await ReadAsync(factory, filter);
        Assert.Equal(3, report.Rejections.FeedbackEvents);
        Assert.Equal(new ReliabilityRejectionCauseDto[]
        {
            new("build", "exit-code", 1), new("implement", "no-changes", 1), new("review", "review-rejected", 1),
        }, report.Rejections.BySourceAndReason);
        Assert.Equal(1, report.Rejections.ExecutionOnlyRows);
        Assert.Equal(new ReliabilityIncidentCountDto("Failed", 1), Assert.Single(report.Rejections.ExecutionOnlyByState));
        Assert.Equal(new ReliabilityIncidentCountDto("Failed", 2), Assert.Single(report.Rejections.AmbiguousFeedbackByState));
        var legacy = await factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics" + filter);
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(report.Legacy));
        Assert.Equal(new ReliabilityOutcomesDto(2, 1, 1, 0, 0, 0, new(0.5, 1, 2, "runs", 0)), report.Total);
        Assert.Equal(2, report.TaskMetrics.AllStartedTasks.AttemptsPerStartedTask.Denominator);
        Assert.Equal(3, report.TaskMetrics.AllStartedTasks.AttemptsPerStartedTask.Numerator);

        // Identical stored events still represent two rows, not one rejection per task/attempt/cause.
        await factory.Store.AddFeedbackAsync(recovered.Id, "implement", verification, task: 1);
        var repeated = await ReadAsync(factory, filter);
        Assert.Equal(4, repeated.Rejections.FeedbackEvents);
        Assert.Equal(new ReliabilityRejectionCauseDto("build", "exit-code", 2), repeated.Rejections.BySourceAndReason[0]);
        Assert.Equal(report.Rejections.ExecutionOnlyRows, repeated.Rejections.ExecutionOnlyRows);
        Assert.Equal(new ReliabilityIncidentCountDto("Failed", 2), Assert.Single(repeated.Rejections.AmbiguousFeedbackByState));
        Assert.Equal(report.Total, repeated.Total);
        Assert.Equal(report.TaskMetrics, repeated.TaskMetrics);

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var selected = await reader.SelectReliabilityRunsAsync(new(Repo: "repo"));
        var recoveredEvidence = await reader.LoadReliabilityMetricsAsync(selected.Single(r => r.Run.Id == recovered.Id));
        var recoveredObservations = ReliabilityRejectionObservations.Project(recoveredEvidence);
        var ids = await ReadFeedbackIdsAsync(factory, recovered.Id);
        Assert.Equal(4, ids.Count);
        var build = await ReadCasesAsync(factory, filter + "&figure=FeedbackEvents&source=build&reason=exit-code");
        Assert.Equal(repeated.Rejections.BySourceAndReason[0].Events, build.TotalCases);
        Assert.Equal(new[] { ids[0], ids[3] }.Select(id => new ReliabilityEvidenceRef(ReliabilityEvidenceKind.Feedback, id)),
            build.Cases.Select(c => c.Evidence));
        Assert.All(build.Cases, row => Assert.Equal(new ReliabilityCaseTarget(recovered.Id, 1), row.Target));
        var noChange = Assert.Single((await ReadCasesAsync(factory, filter + "&figure=LegacyRejectionCause&legacyCause=no-change")).Cases);
        Assert.Equal(new ReliabilityEvidenceRef(ReliabilityEvidenceKind.Feedback, ids[2]), noChange.Evidence);
        var executionOnly = Assert.Single((await ReadCasesAsync(factory, filter + "&figure=ExecutionOnlyIncidents&state=Failed")).Cases);
        Assert.Equal(new ReliabilityCaseTarget(failed.Id, 1), executionOnly.Target);
        Assert.Equal(new ReliabilityEvidenceRef(ReliabilityEvidenceKind.Execution, incident.Id), executionOnly.Evidence);
        var ambiguous = await ReadCasesAsync(factory, filter + "&figure=AmbiguousFeedbackIncidents&state=Failed");
        Assert.Equal(new[] { firstRejected.Id, secondRejected.Id }, ambiguous.Cases.Select(c => c.Evidence!.Id));
        Assert.Empty((await ReadCasesAsync(factory, filter + "&figure=ExecutionOnlyIncidents&state=Stopped")).Cases);
        Assert.Equal(new ReliabilityRejectionEvent[]
        {
            new(ids[0], recovered.Id, 1, "implement", 1, "build", "exit-code"),
            new(ids[1], recovered.Id, 1, "implement", 1, "review", "review-rejected"),
            new(ids[2], recovered.Id, 1, "implement", 2, "implement", "no-changes"),
            new(ids[3], recovered.Id, 1, "implement", 1, "build", "exit-code"),
        }, recoveredObservations.FeedbackEvents);
        Assert.Empty(recoveredObservations.ExecutionOnlyIncidents);
        Assert.Equal(new[]
        {
            new ReliabilityExecutionIncident(firstRejected.Id, recovered.Id, 1, "implement", 1, ExecutionState.Failed),
            new ReliabilityExecutionIncident(secondRejected.Id, recovered.Id, 1, "implement", 2, ExecutionState.Failed),
        }, recoveredObservations.IncidentsWithAmbiguousFeedback);
        var failedEvidence = await reader.LoadReliabilityMetricsAsync(selected.Single(r => r.Run.Id == failed.Id));
        var failedObservations = ReliabilityRejectionObservations.Project(failedEvidence);
        Assert.Empty(failedObservations.FeedbackEvents);
        Assert.Equal(new ReliabilityExecutionIncident(incident.Id, failed.Id, 1, "implement", 1, ExecutionState.Failed),
            Assert.Single(failedObservations.ExecutionOnlyIncidents));

        async Task<AgentExecution> FailedExecutionAsync(Run run, string stage, string role, int attempt, int? task)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, stage, role, "m", attempt, task);
            return await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, "Execution failed");
        }
    }

    [Fact]
    public async Task Run_only_cases_open_exact_feedback_executions_and_final_review_blockers()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        await SetFinishAsync(factory, run.Id, new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero));
        await factory.Store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "build", "exit-code", "First event", "", []));
        await factory.Store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "build", "exit-code", "Second event", "", []));
        var page = await ReadCasesAsync(factory, "?figure=FeedbackEvents&source=build&reason=exit-code");
        var ids = await ReadFeedbackIdsAsync(factory, run.Id);
        Assert.Equal(2, page.TotalCases);
        Assert.Equal(ids, page.Cases.Select(row => row.Evidence!.Id));
        Assert.All(page.Cases, row => Assert.Equal(new ReliabilityCaseTarget(run.Id, null), row.Target));

        var executionIds = new List<long>();
        for (var i = 0; i < 2; i++)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, "verify", "factory", "", attempt: 1);
            await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, null);
            executionIds.Add(execution.Id);
        }
        var incidents = await ReadCasesAsync(factory, "?figure=ExecutionOnlyIncidents&state=Failed");
        Assert.Equal(executionIds, incidents.Cases.Select(row => row.Evidence!.Id));
        Assert.All(incidents.Cases, row => Assert.Equal(new ReliabilityCaseTarget(run.Id, null), row.Target));

        var panel = await factory.Store.AddExecutionAsync(run.Id, "final-review", "review", "m");
        var blocker = new ReviewFinding(RuleSeverity.Must, "guard", "src/File.cs", 7, "The final panel found a missing guard", null);
        var reviewId = await factory.Store.AddReviewAsync(run.Id, new Review(1, panel.Id, false, "Panel verdict", [], [blocker])
            { Reviewer = "code-quality", Round = 1, Status = ReviewStatus.Fail });
        var outcomes = await ReadCasesAsync(factory, "?figure=Stopped");
        var finding = Assert.IsType<ReliabilityBlockingFindingDto>(Assert.Single(outcomes.Cases).LatestBlockingFinding);
        Assert.Equal(reviewId, finding.ReviewId);
        Assert.Null(finding.TaskNumber);

        await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", reviewId, "unreadable time");
        var undatedPanel = Assert.Single((await ReadCasesAsync(factory, "?figure=Stopped")).Cases);
        Assert.True(undatedPanel.LatestBlockingFindingUnavailable);
        Assert.Null(undatedPanel.LatestBlockingFinding);
        // Execution-path reads remain strict; only presentation keeps the verdict with no recorded time.
        await Assert.ThrowsAsync<FormatException>(() => factory.Store.ListReviewsAsync(run.Id));

        var detail = Assert.IsType<RunDetailDto>(await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{run.Id}"));
        var undatedReview = Assert.Single(detail.Reviews!, r => r.Id == reviewId);
        Assert.Null(undatedReview.At);
        Assert.Equal(blocker.Problem, Assert.Single(undatedReview.Findings).Problem);
        Assert.Equal(ids.Select(id => (long?)id), detail.Feedback!.Select(f => f.Id));
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FactoryStateStore();
        context.Services.AddSingleton(store);
        context.Services.AddSingleton<IRunActionSource>(store);
        context.Services.AddSingleton<IRunDetailSource>(new HttpRunDetailSource(factory.Http));
        var cases = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, page.Cases));
        var links = cases.FindAll("td:last-child a").Select(a => a.GetAttribute("href")).ToArray();
        Assert.Equal(ids.Select(id => $"/runs/{run.Id}?feedback={id}"), links);
        var undatedIncidents = await ReadCasesAsync(factory, "?figure=ExecutionOnlyIncidents&state=Failed");
        var executionCases = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, undatedIncidents.Cases));
        Assert.All(executionCases.FindAll("tbody tr"), row => Assert.Contains("Latest blocking finding unavailable", row.TextContent));
        var executionLinks = executionCases.FindAll("td:last-child a").Select(a => a.GetAttribute("href")).ToArray();
        Assert.Equal(executionIds.Select(id => $"/runs/{run.Id}?execution={id}"), executionLinks);
        var reviewCases = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, outcomes.Cases));
        var findingLink = reviewCases.FindAll("tbody td a").Single().GetAttribute("href");
        Assert.Equal($"/runs/{run.Id}?review={reviewId}&finding=0", findingLink);

        var navigation = context.Services.GetRequiredService<NavigationManager>();
        navigation.NavigateTo(executionLinks[0]!);
        RenderFragment<RouteData> found = route => builder =>
        {
            builder.OpenComponent<RouteView>(0);
            builder.AddAttribute(1, nameof(RouteView.RouteData), route);
            builder.CloseComponent();
        };
        var router = context.Render<Router>(p => p.Add(c => c.AppAssembly, typeof(RunDetail).Assembly).Add(c => c.Found, found));
        for (var i = 0; i < executionIds.Count; i++)
        {
            if (i > 0) navigation.NavigateTo(executionLinks[i]!);
            var id = executionIds[i];
            await router.WaitForAssertionAsync(() =>
            {
                Assert.False(router.Find("#run-detail-executions").HasAttribute("hidden"));
                var selected = Assert.Single(router.FindAll(".exec-table tr[aria-current=true]"));
                Assert.Equal($"execution-{id}", selected.Id);
                Assert.Contains($"Selected execution #{id}", selected.TextContent);
            }, NetworkRenderTimeout);
        }
        await CheckSelectionAfterNavigationAsync(links[0]!, ids[0], "First event");
        await CheckSelectionAfterNavigationAsync(links[1]!, ids[1], "Second event");
        navigation.NavigateTo($"/runs/{run.Id}");
        await router.WaitForAssertionAsync(() =>
        {
            Assert.Empty(router.FindAll("article.attempt[aria-current=true]"));
            Assert.Equal(ids.Select(id => $"feedback-{id}"), router.FindAll("article.attempt").Select(a => a.Id));
        }, NetworkRenderTimeout);

        navigation.NavigateTo(findingLink!);
        await router.WaitForAssertionAsync(() =>
        {
            Assert.False(router.Find("#run-detail-reviews").HasAttribute("hidden"));
            var selected = Assert.Single(router.FindAll(".reviews tr[aria-current=true]"));
            Assert.Equal($"review-{reviewId}-finding-0", selected.Id);
            Assert.Contains(blocker.Problem, selected.TextContent);
            Assert.Empty(router.FindAll(".exec-table tr[aria-current=true]"));
        }, NetworkRenderTimeout);

        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", reviewId, MixedSeverityFindings);
        Assert.Equal(1, (await ReadAsync(factory)).Total.Stopped);
        var counted = Assert.Single((await ReadCasesAsync(factory, "?figure=Runs")).Cases);
        Assert.Equal(run.Id, counted.Target.RunId);
        Assert.True(counted.LatestBlockingFindingUnavailable);
        Assert.Null(counted.LatestBlockingFinding);
        navigation.NavigateTo(executionLinks[0]!);
        // Reopen against the amended persisted panel, not the previously rendered detail.
        var damaged = context.Render<RunDetail>(p => p.Add(c => c.Id, run.Id));
        await damaged.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Findings unavailable", damaged.Find(".reviewer-counts").TextContent);
            Assert.NotEmpty(damaged.FindAll($"#execution-{executionIds[0]}"));
        }, NetworkRenderTimeout);

        Task CheckSelectionAfterNavigationAsync(string href, long id, string summary)
        {
            navigation.NavigateTo(href);
            return router.WaitForAssertionAsync(() =>
            {
                Assert.False(router.Find("#run-detail-attempts").HasAttribute("hidden"));
                var selected = Assert.Single(router.FindAll("article.attempt[aria-current=true]"));
                Assert.Equal($"feedback-{id}", selected.Id);
                Assert.Equal($"Selected feedback #{id}", selected.QuerySelector(".feedback-selection")!.TextContent);
                Assert.Equal(summary, selected.QuerySelector(".attempt-summary")!.TextContent);
            }, NetworkRenderTimeout);
        }
    }

    private sealed class HttpRunDetailSource(HttpClient http) : IRunDetailSource
    {
        public Task<RunDetailDto?> GetRunDetailAsync(long runId) => http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{runId}");
    }

    [Fact]
    public async Task Stop_during_repair_remains_an_execution_only_incident_alongside_verification_feedback()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        await SetFinishAsync(factory, run.Id, new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero));
        await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 1, task: 1);
        await factory.Store.AddFeedbackAsync(run.Id, "implement",
            AttemptFeedback.Create(1, "build", "exit-code", "Build rejected", "", []), task: 1);
        await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);

        var report = await ReadAsync(factory);
        Assert.Equal(1, report.Rejections.FeedbackEvents);
        Assert.Equal(new ReliabilityRejectionCauseDto("build", "exit-code", 1), Assert.Single(report.Rejections.BySourceAndReason));
        Assert.Equal(1, report.Rejections.ExecutionOnlyRows);
        Assert.Equal(new ReliabilityIncidentCountDto("Stopped", 1), Assert.Single(report.Rejections.ExecutionOnlyByState));
        Assert.Empty(report.Rejections.AmbiguousFeedbackByState);
    }

    [Fact]
    public async Task Already_satisfied_requires_the_v1_record_and_the_exact_successful_task_review()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Succeeded, repo: "repo");
        var other = await factory.SeedRunAsync(RunState.Succeeded, repo: "other");
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        await SetFinishAsync(factory, run.Id, finish);
        await SetFinishAsync(factory, other.Id, finish);
        TaskDraft draft = new("Same title", "Owns AC1", ["AC1"], []);
        var original = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [draft]));
        Assert.Equal(1, original.Number);
        await factory.Store.SetTaskStateAsync(run.Id, original.Number, TaskState.Done);
        var replacement = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 2, [draft]));
        await factory.Store.SetTaskStateAsync(run.Id, replacement.Number, TaskState.Done);
        await UpdateAsync(factory, $"UPDATE tasks SET explanation = $value WHERE run_id = $id AND number = {replacement.Number}",
            run.Id, "The implementer said it was already done.");

        var review = await factory.Store.AddExecutionAsync(run.Id, "already-satisfied-review", "review", "m", attempt: 1, task: original.Number);
        await factory.Store.FinishExecutionAsync(review.Id, ExecutionState.Succeeded, 0, 0, null);
        var panel = await factory.Store.AddExecutionAsync(run.Id, "final-review", "review", "m");
        await factory.Store.FinishExecutionAsync(panel.Id, ExecutionState.Succeeded, 0, 0, null);
        await factory.Store.AddReviewAsync(run.Id, new Review(1, panel.Id, true, "Panel passed", [], [])
            { Round = 1, Reviewer = "panel-reviewer", Status = ReviewStatus.Pass });
        await factory.Store.AddFeedbackAsync(run.Id, "implement",
            AttemptFeedback.Create(1, "implement", "no-changes", "No changes", "", []), task: replacement.Number);

        // Literal synthetic output from #77 SatisfactionRecord.Encode (7650a9b); only the generated ID is bound.
        const string wire = """
            cfactory:already-satisfied:v1:{"reviewExecutionId":123,"candidate":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","proposal":[{"criterion":"AC1","file":"src/Example.cs","line":7,"observation":"The guard exists","verification":"guard regression","verificationFile":"tests/ExampleTests.cs","verificationLine":12,"command":"host-tests"}],"independentEvidence":[{"criterion":"AC1","file":"src/Example.cs","line":7,"observation":"Reviewed the guard and test","verification":"guard regression","verificationFile":"tests/ExampleTests.cs","verificationLine":12,"command":"host-tests"}]}
            """;
        var record = wire.Replace("\"reviewExecutionId\":123", $"\"reviewExecutionId\":{review.Id.ToString(CultureInfo.InvariantCulture)}",
            StringComparison.Ordinal);
        const string originalRow = "WHERE run_id = $id AND number = 1";
        var report = await ExpectOutcomeAsync(0); // No structured legacy positives.
        Assert.Null((await ReadTimelineAsync()).AlreadySatisfied); // A successful execution alone is not evidence.
        await SetRecordAsync(record);
        var positive = await ExpectOutcomeAsync(1);
        var established = Assert.Single((await ReadCasesAsync(factory, "?repo=repo&figure=AlreadySatisfied")).Cases);
        Assert.Equal(new ReliabilityCaseTarget(run.Id, original.Number), established.Target);
        var notEstablished = Assert.Single((await ReadCasesAsync(factory, "?repo=repo&figure=NotEstablished")).Cases);
        Assert.Equal(new ReliabilityCaseTarget(run.Id, replacement.Number), notEstablished.Target);
        var timeline = await ReadTimelineAsync(established.Target);
        var satisfaction = Assert.IsType<TaskTimelineSatisfactionDto>(timeline.AlreadySatisfied);
        Assert.Equal(review.Id, satisfaction.ReviewExecutionId);
        Assert.Equal("already-satisfied-review", Assert.Single(timeline.Events, e => e.Execution?.Id == review.Id).Execution?.Stage);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", satisfaction.Candidate);
        Assert.Equal("The guard exists", Assert.Single(satisfaction.Proposal).Observation);
        Assert.Equal(new TaskTimelineCriterionEvidenceDto("AC1", "src/Example.cs", 7, "Reviewed the guard and test",
            "guard regression", "tests/ExampleTests.cs", 12, "host-tests"), Assert.Single(satisfaction.IndependentEvidence));
        Assert.Null((await ReadTimelineAsync(notEstablished.Target)).AlreadySatisfied);
        // The dashboard must show recorded material literally, even if it looks like markup.
        await SetRecordAsync(record.Replace("Reviewed the guard and test", "Reviewed the guard and test <em>reference</em>", StringComparison.Ordinal));
        await AssertRenderedEvidenceAsync(established.Target);
        Assert.Equal(report.Total, positive.Total);
        Assert.Equal(report.TaskMetrics, positive.TaskMetrics);
        Assert.Equal(JsonSerializer.Serialize(report.Rejections), JsonSerializer.Serialize(positive.Rejections));
        Assert.Equal(JsonSerializer.Serialize(report.Legacy), JsonSerializer.Serialize(positive.Legacy));

        var malformedRecords = new[]
        {
            record.Replace("v1:", "v2:", StringComparison.Ordinal),
            record[..^1], // invalid JSON
            record.Replace("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", " ", StringComparison.Ordinal),
            record.Replace("\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"", "{\"unrelated\":\"x\"}", StringComparison.Ordinal),
            record.Replace("\"proposal\":[", "\"other\":[", StringComparison.Ordinal),
            record.Replace("\"proposal\":[{\"criterion\":\"AC1\"", "\"proposal\":[{\"criterion\":\"AC2\"", StringComparison.Ordinal),
            record.Replace("\"independentEvidence\":[{\"criterion\":\"AC1\"", "\"independentEvidence\":[{\"criterion\":\"AC2\"", StringComparison.Ordinal),
            record[..record.IndexOf("\"independentEvidence\":", StringComparison.Ordinal)] + "\"independentEvidence\":[]}",
            record.Replace("\"line\":7", "\"line\":0", StringComparison.Ordinal),
            record.Replace("\"The guard exists\"", "{\"unrelated\":\"x\"}", StringComparison.Ordinal),
            record.Replace("\"verificationLine\":12", "\"verificationLine\":\"12\"", StringComparison.Ordinal),
            // Valid JSON string tokens with an unpaired surrogate must fail when decoded.
            record.Replace("\"command\":\"host-tests\"}]}", "\"command\":\"\\uD800\"}]}", StringComparison.Ordinal),
            record.Replace("\"verificationFile\":\"tests/ExampleTests.cs\"", "\"verificationFile\":\"\\uD800\"", StringComparison.Ordinal),
        };
        foreach (var malformed in malformedRecords)
        {
            await SetRecordAsync(malformed);
            await ExpectOutcomeAsync(0);
            Assert.Null((await ReadTimelineAsync()).AlreadySatisfied);
        }
        await SetRecordAsync(record.Replace("\"verificationLine\":12", "\"verificationLine\":null", StringComparison.Ordinal)
            .Replace("\"tests/ExampleTests.cs\"", "null", StringComparison.Ordinal)
            .Replace("\"host-tests\"", "null", StringComparison.Ordinal));
        await ExpectOutcomeAsync(1);
        await SetRecordAsync(record);

        // Keep the entire canonical record but move the review to the same-title replacement, another run,
        // a different stage or role, a failed execution, or a fractional identity that would narrow to the original.
        await RejectExecutionMutationAsync("task", replacement.Number.ToString(CultureInfo.InvariantCulture), "1");
        await RejectExecutionMutationAsync("run_id", other.Id.ToString(CultureInfo.InvariantCulture), run.Id.ToString(CultureInfo.InvariantCulture));
        await RejectExecutionMutationAsync("stage", "review", "already-satisfied-review");
        await RejectExecutionMutationAsync("role", "implement", "review");
        await RejectExecutionMutationAsync("state", "Failed", "Succeeded");
        await RejectExecutionMutationAsync("task", "1.5", "1");

        await RejectTaskMutationAsync("criteria", "[\"AC1\",\"AC2\"]", "[\"AC1\"]");
        await RejectTaskMutationAsync("state", "Replaced", "Done");
        await RejectTaskMutationAsync("fix_round", "1", null);
        await RejectTaskMutationAsync("commit_sha", "task-commit", null);

        // R83-B2: the execution still has integer task 1; only the persisted Done task number changes.
        await UpdateAsync(factory, $"UPDATE tasks SET number = 1.5 {originalRow}", run.Id, null);
        await ExpectOutcomeAsync(0);
        await UpdateAsync(factory, "UPDATE tasks SET number = 1 WHERE run_id = $id AND number = 1.5", run.Id, null);
        await ExpectOutcomeAsync(1);

        Task SetRecordAsync(string explanation) =>
            UpdateAsync(factory, $"UPDATE tasks SET explanation = $value {originalRow}", run.Id, explanation);

        async Task<ReliabilityReportDto> ExpectOutcomeAsync(int established)
        {
            var current = await ReadAsync(factory, "?repo=repo");
            Assert.Equal(new ReliabilitySatisfactionMetricsDto(established, 2 - established), current.AlreadySatisfied);
            Assert.Equal(1, current.Rejections.FeedbackEvents);
            Assert.Equal(new ReliabilityRejectionCauseDto("implement", "no-changes", 1), Assert.Single(current.Rejections.BySourceAndReason));
            return current;
        }

        async Task<TaskTimelineDto> ReadTimelineAsync(ReliabilityCaseTarget? target = null)
        {
            target ??= new(run.Id, original.Number);
            return Assert.IsType<TaskTimelineDto>(await factory.Http.GetFromJsonAsync<TaskTimelineDto>(
                $"/api/runs/{target.RunId}/tasks/{target.TaskNumber}/timeline"));
        }

        async Task AssertRenderedEvidenceAsync(ReliabilityCaseTarget target)
        {
            await using var hub = await HubHost.StartAsync();
            using var link = new DashboardLink(hub.Url, factory.Store, TimeSpan.FromMilliseconds(100));
            await link.StartAsync(CancellationToken.None);
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (!hub.Store.FactoryConnected) await Task.Delay(20, timeout.Token);

                using var context = new BunitContext();
                context.Services.AddSingleton(hub.Store);
                context.Services.AddSingleton<ITaskTimelineSource>(hub.Store);
                var href = context.Render<ReliabilityCaseLink>(p => p.Add(c => c.Target, target)).Find("a").GetAttribute("href");
                context.Services.GetRequiredService<NavigationManager>().NavigateTo(href!);
                RenderFragment<RouteData> found = route => builder =>
                {
                    builder.OpenComponent<RouteView>(0);
                    builder.AddAttribute(1, nameof(RouteView.RouteData), route);
                    builder.CloseComponent();
                };
                var router = context.Render<Router>(p => p.Add(c => c.AppAssembly, typeof(TaskTimeline).Assembly).Add(c => c.Found, found));
                var page = router.FindComponent<TaskTimeline>();
                await page.WaitForAssertionAsync(() =>
                {
                    var section = page.Find("section[aria-labelledby=task-timeline-satisfaction]");
                    Assert.Contains("Already satisfied — recorded evidence", section.TextContent);
                    Assert.Contains("Independent evidence", section.TextContent);
                    Assert.Contains("AC1 · src/Example.cs:7 · Reviewed the guard and test <em>reference</em>", section.TextContent);
                    Assert.Empty(section.QuerySelectorAll("em"));
                    Assert.Contains("tests/ExampleTests.cs:12", section.TextContent);
                    Assert.Contains("Recorded command: host-tests", section.TextContent);
                    var executionLink = Assert.Single(section.QuerySelectorAll("a"));
                    Assert.Equal($"{href}#execution-{review.Id}", executionLink.GetAttribute("href"));
                    Assert.Contains("already-satisfied-review · Succeeded", page.Find($"#execution-{review.Id}").TextContent);
                }, NetworkRenderTimeout);
            }
            finally
            {
                await link.StopAsync(CancellationToken.None);
            }
        }

        async Task RejectExecutionMutationAsync(string column, string changed, string restored)
        {
            var sql = $"UPDATE executions SET {column} = $value WHERE id = $id";
            await UpdateAsync(factory, sql, review.Id, changed);
            await ExpectOutcomeAsync(0);
            Assert.Null((await ReadTimelineAsync()).AlreadySatisfied);
            await UpdateAsync(factory, sql, review.Id, restored);
        }

        async Task RejectTaskMutationAsync(string column, string changed, string? restored)
        {
            var sql = $"UPDATE tasks SET {column} = $value {originalRow}";
            await UpdateAsync(factory, sql, run.Id, changed);
            await ExpectOutcomeAsync(0);
            await UpdateAsync(factory, sql, run.Id, restored);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Run_case_opens_with_unavailable_verdict_but_preserves_legacy_absent_status(bool panel)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var task = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]));
        var execution = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", task: panel ? null : task.Number);
        var id = await factory.Store.AddReviewAsync(run.Id, new Review(1, execution.Id, true, "Persisted review", [], [], Task: execution.Task)
            { Reviewer = panel ? "acceptance" : null, Round = panel ? 1 : null });
        var path = $"/api/runs/{run.Id}";
        var legacy = Assert.IsType<RunDetailDto>(await factory.Http.GetFromJsonAsync<RunDetailDto>(path));
        Assert.Equal("approved", Assert.Single(legacy.Reviews!).Outcome);
        if (panel) Assert.Equal("pass", Assert.Single(legacy.Evidence!.Reviewers).Status);

        await UpdateAsync(factory, "UPDATE reviews SET status = $value WHERE id = $id", id, "Unreadable");
        var counted = Assert.Single((await ReadCasesAsync(factory, "?figure=Runs")).Cases);
        using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FactoryStateStore();
        ui.Services.AddSingleton(store);
        ui.Services.AddSingleton<IRunActionSource>(store);
        ui.Services.AddSingleton<IRunDetailSource>(new HttpRunDetailSource(factory.Http));
        var table = ui.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, new[] { counted }));
        var href = table.Find("th[scope=row] a").GetAttribute("href");
        Assert.Equal($"/runs/{run.Id}", href);
        ui.Services.GetRequiredService<NavigationManager>().NavigateTo(href!);
        using var response = await factory.Http.GetAsync(path);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var detail = Assert.IsType<RunDetailDto>(await response.Content.ReadFromJsonAsync<RunDetailDto>());
        Assert.Equal("unavailable", Assert.Single(detail.Reviews!).Outcome);
        if (panel) Assert.Equal("unavailable", Assert.Single(detail.Evidence!.Reviewers).Status);
        var page = ui.Render<RunDetail>(p => p.Add(c => c.Id, run.Id));
        await page.WaitForAssertionAsync(() =>
        {
            Assert.Equal("Verdict unavailable", page.Find(".review-outcome").TextContent);
            if (panel) Assert.Equal("Verdict unavailable", page.Find(".reviewer-badge").TextContent);
            Assert.Single(page.FindAll($"#execution-{execution.Id}"));
        }, NetworkRenderTimeout);
        await Assert.ThrowsAsync<ArgumentException>(() => factory.Store.ListReviewsAsync(run.Id));
    }

    [Fact]
    public async Task Historical_unreadable_panel_blocks_actions_without_hiding_current_verdict()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.ReviewFailed, repo: "repo");
        var finding = new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing guard", null);
        async Task<long> Round(int round)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, $"review:acceptance#{round}", "review", "m");
            return await factory.Store.AddReviewAsync(run.Id, new Review(1, execution.Id, false, "Panel verdict", [], [finding])
                { Reviewer = "acceptance", Round = round, Status = ReviewStatus.Fail });
        }
        var earlier = await Round(1);
        await Round(2);
        using var ui = new BunitContext();
        ui.Services.AddSingleton<IRunActionSource>(new FactoryStateStore());
        async Task<IRenderedComponent<ReviewPanelBlock>> RenderPanelAsync()
        {
            var detail = Assert.IsType<RunDetailDto>(await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{run.Id}"));
            return ui.Render<ReviewPanelBlock>(p => p.Add(c => c.Evidence, detail.Evidence!).Add(c => c.State, detail.Run.State).Add(c => c.RunId, run.Id));
        }
        var healthy = await RenderPanelAsync();
        Assert.False(healthy.Find(".panel-accept").HasAttribute("disabled"));
        Assert.False(healthy.Find(".panel-send-all").HasAttribute("disabled"));
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", earlier, MixedSeverityFindings);
        var damaged = await RenderPanelAsync();
        Assert.Contains("Panel actions unavailable", damaged.Markup);
        Assert.Empty(damaged.FindAll(".panel-controls, .panel-check"));
        Assert.Contains("Missing guard", damaged.Find(".reviewer-fail").TextContent);
        await Assert.ThrowsAsync<ArgumentException>(() => factory.Store.ListReviewsAsync(run.Id));
    }

    private const string MixedSeverityFindings =
        """[{"severity":"must","problem":"Missing guard"},{"severity":"invalid","problem":"Unreadable sibling"}]""";

    [Fact]
    public async Task Case_blocker_summary_distinguishes_unreadable_findings_from_no_findings()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        await SetFinishAsync(factory, run.Id, new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero));
        var task = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]));
        await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 1, task: task.Number);
        var review = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt: 1, task: task.Number);
        var reviewId = await factory.Store.AddReviewAsync(run.Id, new Review(1, review.Id, false, "Review", [], [], Task: task.Number));

        var readable = await ReadRowsAsync();
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", reviewId, MixedSeverityFindings);
        var unreadable = await ReadRowsAsync();
        Assert.All(readable, row =>
        {
            Assert.Null(row.LatestBlockingFinding);
            Assert.False(row.LatestBlockingFindingUnavailable);
        });
        Assert.All(unreadable, row =>
        {
            Assert.Null(row.LatestBlockingFinding);
            Assert.True(row.LatestBlockingFindingUnavailable);
        });
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var store = new FactoryStateStore();
        context.Services.AddSingleton(store);
        context.Services.AddSingleton<IRunActionSource>(store);
        context.Services.AddSingleton<IRunDetailSource>(new HttpRunDetailSource(factory.Http));
        var table = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, readable.Concat(unreadable).ToArray()));
        var rows = table.FindAll("tbody tr");
        Assert.Equal(4, rows.Count);
        Assert.All(rows.Take(2), row => Assert.Contains("None recorded in available evidence", row.TextContent));
        Assert.All(rows.Skip(2), row =>
        {
            Assert.Contains("Latest blocking finding unavailable", row.TextContent);
            Assert.DoesNotContain("None recorded", row.TextContent);
        });

        var href = rows[2].QuerySelector("th[scope=row] a")!.GetAttribute("href");
        Assert.Equal($"/runs/{run.Id}", href);
        context.Services.GetRequiredService<NavigationManager>().NavigateTo(href!);
        using var detailResponse = await factory.Http.GetAsync($"/api/runs/{run.Id}");
        Assert.Equal(System.Net.HttpStatusCode.OK, detailResponse.StatusCode);
        var destination = context.Render<RunDetail>(p => p.Add(c => c.Id, run.Id));
        await destination.WaitForAssertionAsync(() =>
        {
            Assert.Contains("Findings unavailable", destination.Find(".reviews").TextContent);
            Assert.Single(destination.FindAll($"#execution-{review.Id}"));
        }, NetworkRenderTimeout);
        await Assert.ThrowsAsync<ArgumentException>(() => factory.Store.ListReviewsAsync(run.Id));

        await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", reviewId, "2021-01-03T00:00:00Z");
        var laterExecution = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt: 2, task: task.Number);
        var later = await factory.Store.AddReviewAsync(run.Id, new Review(2, laterExecution.Id, false, "Later review", [],
            [new(RuleSeverity.Must, null, null, null, "Still missing a guard", null)], Task: task.Number));
        await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", later, "2021-01-04T00:00:00Z");
        Assert.All(await ReadRowsAsync(), row =>
        {
            Assert.Equal(later, Assert.IsType<ReliabilityBlockingFindingDto>(row.LatestBlockingFinding).ReviewId);
            Assert.False(row.LatestBlockingFindingUnavailable);
        });

        async Task<ReliabilityCaseDto[]> ReadRowsAsync()
        {
            var runCase = Assert.Single((await ReadCasesAsync(factory, "?figure=Runs")).Cases);
            var taskCase = Assert.Single((await ReadCasesAsync(factory, "?figure=AttemptsPerStartedTask")).Cases);
            Assert.Equal(new ReliabilityCaseTarget(run.Id, null), runCase.Target);
            Assert.Equal(new ReliabilityCaseTarget(run.Id, task.Number), taskCase.Target);
            return [runCase, taskCase];
        }
    }

    [Fact]
    public async Task Repair_progress_uses_numbered_review_history_without_inferring_blocker_resolution()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        await SetFinishAsync(factory, run.Id, finish);
        TaskDraft draft = new("Shared title", "Description", ["AC1"], []);
        var original = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [draft]));
        await factory.Store.SetTaskStateAsync(run.Id, original.Number, TaskState.Replaced);
        var replacement = Assert.Single(await factory.Store.AddTasksAsync(run.Id, 2, [draft]));
        var must = new ReviewFinding(RuleSeverity.Must, null, "src/File.cs", 1, "A guard is missing", null, Criterion: "AC1");

        // Deliberately insert out of order. Neither ID nor attempt alone defines chronology.
        var repeated = await ReviewAsync(original.Number, 2, false, 2, [must with { Criterion = "ac1", Origin = "unresolved" }]);
        var first = await ReviewAsync(original.Number, 1, false, 1, [must]);
        var regression = await ReviewAsync(replacement.Number, 1, false, 3, [must with { Origin = "regression", History = "repeat" }]);
        // A task number alone does not make a panel verdict ordinary. Same wording without findings is not a resolution.
        await ReviewAsync(original.Number, 3, true, 4, [], panel: true);
        await ReviewAsync(null, 3, false, 5, [must with { Origin = "unresolved" }]);
        await ReviewAsync(original.Number, 3, false, 6, []);
        var malformed = await ReviewAsync(original.Number, 4, true, 7, []);
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", malformed, "not JSON");
        var contradictory = await ReviewAsync(original.Number, 4, true, 8, [], status: ReviewStatus.Fail);

        const string filter = "?repo=repo&since=2021-01-04&until=2021-01-04";
        var before = (await ReadAsync(factory, filter)).RepairProgress;
        Assert.Equal(new ReliabilityRepairMetricsDto(3, 1, 1, 1, 0, 3, 1, 0, 0, 0, 2), before);
        Assert.Null(before.FirstRepairResolutionRate); // No independently linked disposition is not a zero-resolution rate.

        var advisory = await ReviewAsync(original.Number, 4, false, 9, [must with { Severity = RuleSeverity.Should }]);
        var withAdvisory = before with { HistoricalRepeats = 2 };
        Assert.Equal(withAdvisory, (await ReadAsync(factory, filter)).RepairProgress);

        var undated = await ReviewAsync(original.Number, 4, true, 10, [], status: ReviewStatus.Fail);
        await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", undated, "unreadable time");
        Assert.Equal(withAdvisory, (await ReadAsync(factory, filter)).RepairProgress);

        var invalidSeverity = await ReviewAsync(original.Number, 4, true, 11, [], status: ReviewStatus.Pass);
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", invalidSeverity,
            """[{"severity":"must, should","problem":"Invalid severity is not a clean verdict"}]""");
        var withUnreadable = withAdvisory with { UnreadableFindingReviews = 2 };
        Assert.Equal(withUnreadable, (await ReadAsync(factory, filter)).RepairProgress);

        // A later review can have a lower attempt number after a retry.
        var approved = await ReviewAsync(original.Number, 1, true, 12, [], status: ReviewStatus.Pass);
        var approvedAgain = await ReviewAsync(original.Number, 2, true, 13, []);
        var after = (await ReadAsync(factory, filter)).RepairProgress;
        Assert.Equal(withUnreadable with { TaskReviewClearances = 1 }, after);

        foreach (var (figure, ids) in new (ReliabilityFigure, long[])[]
        {
            (ReliabilityFigure.BlockingFindings, [repeated, first, regression]),
            (ReliabilityFigure.RecordedUnresolvedFindings, [repeated]),
            (ReliabilityFigure.RecordedRegressionFindings, [regression]),
            (ReliabilityFigure.HistoricalRepeats, [repeated, advisory]),
            (ReliabilityFigure.BlockerResolutionUnavailable, [repeated, first, regression]),
            (ReliabilityFigure.UnreadableFindingReviews, [malformed, invalidSeverity]),
            (ReliabilityFigure.TaskReviewClearances, [approved]),
        })
        {
            var cases = await ReadCasesAsync(factory, filter + $"&figure={figure}");
            Assert.Equal(ids.Length, cases.TotalCases);
            Assert.Equal(ids, cases.Cases.Select(c => c.Evidence!.Id));
            Assert.All(cases.Cases, row =>
            {
                var isReplacement = row.Evidence!.Id == regression;
                Assert.Equal(new ReliabilityCaseTarget(run.Id, isReplacement ? replacement.Number : original.Number), row.Target);
                if (isReplacement)
                {
                    Assert.Equal(regression, row.LatestBlockingFinding!.ReviewId);
                    Assert.False(row.LatestBlockingFindingUnavailable);
                }
                else
                {
                    // A more recent unreadable review could supersede the latest readable blocker.
                    Assert.Null(row.LatestBlockingFinding);
                    Assert.True(row.LatestBlockingFindingUnavailable);
                }
            });
        }

        var reader = Assert.IsAssignableFrom<IReliabilityReader>(factory.Store);
        var selected = Assert.Single(await reader.SelectReliabilityRunsAsync(new(Repo: "repo")));
        var progress = ReliabilityTaskRepair.Project(await reader.LoadReliabilityMetricsAsync(selected)).ToDictionary(t => t.TaskNumber);
        Assert.Equal(2, progress.Count);
        var originalProgress = progress[original.Number];
        Assert.Equal(run.Id, originalProgress.RunId);
        var datedReviews = originalProgress.Reviews.Where(r => r.ReviewId != undated).ToArray();
        Assert.Equal(first, datedReviews[0].ReviewId);
        Assert.Equal(repeated, datedReviews[1].ReviewId);
        var firstBlocker = Assert.Single(datedReviews[0].BlockingFindings);
        Assert.Null(firstBlocker.Finding.Origin);
        Assert.False(firstBlocker.HistoricalRepeat);
        var repeat = Assert.Single(datedReviews[1].BlockingFindings);
        Assert.Equal("unresolved", repeat.Finding.Origin);
        Assert.True(repeat.HistoricalRepeat);
        Assert.Equal(repeat, originalProgress.LatestRecordedBlockingFinding);
        var advisoryReview = originalProgress.Reviews.Single(r => r.ReviewId == advisory);
        var advisoryRepeat = Assert.Single(advisoryReview.Findings);
        Assert.True(advisoryRepeat.HistoricalRepeat);
        Assert.Null(advisoryRepeat.Resolution);
        Assert.Empty(advisoryReview.BlockingFindings);
        Assert.Equal(approved, Assert.Single(originalProgress.Reviews, r => r.ClearsTaskReview).ReviewId);
        Assert.False(originalProgress.Reviews.Single(r => r.ReviewId == malformed).FindingsAvailable);
        var invalidReview = originalProgress.Reviews.Single(r => r.ReviewId == invalidSeverity);
        Assert.False(invalidReview.FindingsAvailable);
        Assert.False(invalidReview.ClearsTaskReview);
        Assert.False(originalProgress.Reviews.Single(r => r.ReviewId == contradictory).ClearsTaskReview);
        Assert.False(originalProgress.Reviews.Single(r => r.ReviewId == approvedAgain).ClearsTaskReview);
        var replacementBlocker = Assert.Single(Assert.Single(progress[replacement.Number].Reviews).BlockingFindings);
        Assert.Equal(regression, replacementBlocker.ReviewId);
        Assert.Equal("regression", replacementBlocker.Finding.Origin);
        Assert.False(replacementBlocker.HistoricalRepeat);
        Assert.All(progress.Values.SelectMany(t => t.Reviews).SelectMany(r => r.BlockingFindings),
            b => Assert.Equal(ReliabilityBlockerResolution.Unavailable, b.Resolution));

        // A second dated rejection/approval pair establishes another clearance on the same task.
        await ReviewAsync(original.Number, 3, false, 14, []);
        var secondApproval = await ReviewAsync(original.Number, 4, true, 15, [], status: ReviewStatus.Pass);
        var twoClearances = after with { TaskReviewClearances = 2 };
        Assert.Equal(twoClearances, (await ReadAsync(factory, filter)).RepairProgress);

        // The extra clean approval has an unreadable timestamp. It might be the first approval
        // for either pair, but does not erase the two clearances established by the dated order.
        await UpdateAsync(factory, "UPDATE reviews SET status = $value WHERE id = $id", undated, nameof(ReviewStatus.Pass));
        Assert.Equal(twoClearances with { ClearancesWithUncertainAttribution = 2 },
            (await ReadAsync(factory, filter)).RepairProgress);
        var uncertain = await ReadCasesAsync(factory, filter + "&figure=ClearancesWithUncertainAttribution");
        Assert.Equal(new[] { approved, secondApproval }, uncertain.Cases.Select(c => c.Evidence!.Id));
        var withUndatedApproval = ReliabilityTaskRepair.Project(await reader.LoadReliabilityMetricsAsync(selected))
            .Single(t => t.TaskNumber == original.Number);
        Assert.Equal(new[] { approved, secondApproval }, withUndatedApproval.Reviews.Where(r => r.ClearsTaskReview).Select(r => r.ReviewId));
        Assert.Equal(new[] { approved, secondApproval }, withUndatedApproval.Reviews
            .Where(r => r.ClearanceAttributionUncertain).Select(r => r.ReviewId));

        // With a blocker the undated row cannot clear anything, but can now be an earlier
        // match for the first dated blocker without undoing established dated matches.
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", undated,
            """[{"severity":"must","file":"src/File.cs","criterion":"AC1","problem":"Undated guard finding"}]""");
        Assert.Equal(twoClearances with { BlockingFindings = 4, BlockerResolutionUnavailable = 4 },
            (await ReadAsync(factory, filter)).RepairProgress);
        var ambiguousOrder = ReliabilityTaskRepair.Project(await reader.LoadReliabilityMetricsAsync(selected))
            .Single(t => t.TaskNumber == original.Number);
        Assert.Null(Assert.Single(ambiguousOrder.Reviews.Single(r => r.ReviewId == first).BlockingFindings).HistoricalRepeat);
        Assert.True(Assert.Single(ambiguousOrder.Reviews.Single(r => r.ReviewId == repeated).BlockingFindings).HistoricalRepeat);
        Assert.Null(ambiguousOrder.LatestRecordedBlockingFinding);
        var ambiguousCases = await ReadCasesAsync(factory, filter + "&figure=BlockingFindings");
        var originalCase = Assert.Single(ambiguousCases.Cases, row => row.Evidence?.Id == undated);
        Assert.Null(originalCase.LatestBlockingFinding);
        Assert.True(originalCase.LatestBlockingFindingUnavailable);
        var replacementCase = Assert.Single(ambiguousCases.Cases, row => row.Target.TaskNumber == replacement.Number);
        Assert.Equal(regression, replacementCase.LatestBlockingFinding!.ReviewId);
        Assert.False(replacementCase.LatestBlockingFindingUnavailable);
        var runCase = Assert.Single((await ReadCasesAsync(factory, filter + "&figure=Runs")).Cases);
        Assert.Null(runCase.LatestBlockingFinding);
        Assert.True(runCase.LatestBlockingFindingUnavailable);
        using var context = new BunitContext();
        var table = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, new[] { originalCase, runCase }));
        Assert.All(table.FindAll("tbody tr"), row =>
        {
            Assert.Contains("Latest blocking finding unavailable", row.TextContent);
            Assert.DoesNotContain("None recorded", row.TextContent);
        });

        async Task<long> ReviewAsync(int? task, int attempt, bool approved, int minute, IReadOnlyList<ReviewFinding> findings,
            bool panel = false, ReviewStatus? status = null)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, panel ? "final-review" : "review", "review", "m", attempt, task);
            await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            var id = await factory.Store.AddReviewAsync(run.Id, new Review(attempt, execution.Id, approved,
                "The prior guard was resolved", [], findings, Task: task)
            {
                Round = panel ? 1 : null, Reviewer = panel ? "panel" : null, Status = status,
            });
            await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", id,
                finish.AddMinutes(minute - 15).ToString("O", CultureInfo.InvariantCulture));
            return id;
        }
    }

    [Fact]
    public async Task First_repair_coverage_requires_a_unique_recheck_on_the_next_persisted_pass()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "first-repair");
        var date = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        await SetFinishAsync(factory, run.Id, date);
        int minute = 0;
        var must = new ReviewFinding(RuleSeverity.Must, null, "PRIVATE-PATH.cs", 1, "PRIVATE-FINDING", null, Criterion: "AC1");
        var advisory = must with { Severity = RuleSeverity.Should };
        const string query = "?repo=first-repair";

        var approvalTask = await TaskAsync();
        await PassAsync(approvalTask, 1);
        var approvalSource = await VerdictAsync(approvalTask, 1, [must, must, must, must, must]);
        var approvalPass = await PassAsync(approvalTask, 2);
        var approval = await VerdictAsync(approvalTask, 2, [], approved: true);
        var approvalOnly = await ReadAsync(factory, query);
        AssertBasis(approvalOnly, 0, 5, null);
        Assert.Equal(1, approvalOnly.RepairProgress.TaskReviewClearances);
        Assert.Equal(Enumerable.Range(0, 5).Select(i => new ReliabilityFirstRepairCaseDto(run.Id, approvalTask,
            approvalSource.Row, approvalSource.Execution, i, "no-linked-disposition", approvalPass, approval.Row, approval.Execution, null)),
            approvalOnly.FirstRepairCoverage.Cases);
        Assert.Equal(5, approvalOnly.FirstRepairCoverage.TotalCases);
        Assert.Equal(5, approvalOnly.FirstRepairCoverage.UnknownFindingsByReason["no-linked-disposition"]);
        Assert.Empty(approvalOnly.FirstRepairCoverage.ExcludedHistoriesByReason);

        var linkedTask = await TaskAsync();
        await PassAsync(linkedTask, 1);
        var source = await VerdictAsync(linkedTask, 1, [advisory, must, must with { Problem = "Different obligation, same anchor" }]);
        var linkedPass = await PassAsync(linkedTask, 2);
        var linked = await VerdictAsync(linkedTask, 2, [advisory, Recheck(source.Execution),
            Recheck(approvalSource.Execution, 2), Recheck(source.Execution, 2) with { Origin = "regression" }]);

        var missingTask = await TaskAsync();
        await PassAsync(missingTask, 1);
        var missing = await VerdictAsync(missingTask, 1, [must]);

        var stoppedTask = await TaskAsync();
        await PassAsync(stoppedTask, 1);
        var stopped = await VerdictAsync(stoppedTask, 1, [must]);
        var interrupted = await PassAsync(stoppedTask, 2, ExecutionState.Stopped);
        await PassAsync(stoppedTask, 3);
        await VerdictAsync(stoppedTask, 3, [Recheck(stopped.Execution)]);

        var unreadableTask = await TaskAsync();
        await PassAsync(unreadableTask, 1);
        var unreadableSource = await VerdictAsync(unreadableTask, 1, [must]);
        var unreadablePass = await PassAsync(unreadableTask, 2);
        var unreadable = await VerdictAsync(unreadableTask, 2, [must]);
        await UpdateAsync(factory, "UPDATE reviews SET findings = $value WHERE id = $id", unreadable.Row, "not JSON");
        await PassAsync(unreadableTask, 3);
        await VerdictAsync(unreadableTask, 3, [Recheck(unreadableSource.Execution)]);

        var ambiguousTask = await TaskAsync();
        await PassAsync(ambiguousTask, 1);
        var ambiguousSource = await VerdictAsync(ambiguousTask, 1, [must]);
        var ambiguousPass = await PassAsync(ambiguousTask, 2);
        var ambiguous = await VerdictAsync(ambiguousTask, 2, [Recheck(ambiguousSource.Execution), Recheck(ambiguousSource.Execution)]);

        var malformedTask = await TaskAsync();
        await PassAsync(malformedTask, 1);
        var malformed = await VerdictAsync(malformedTask, 1, [must]);
        await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", malformed.Row, "unreadable time");
        var legacy = await VerdictAsync(null, 1, [must]);

        using var response = await factory.Http.GetAsync(PathToReport + query);
        response.EnsureSuccessStatusCode();
        var payload = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("PRIVATE-", payload);
        var report = (await response.Content.ReadFromJsonAsync<ReliabilityReportDto>())!;
        AssertBasis(report, 1, 10, 0);
        Assert.Equal(1, report.RepairProgress.TaskReviewClearances);
        Assert.Equal(1, report.FirstRepairCoverage.ExcludedHistoriesByReason["unattributed-review"]);
        Assert.Equal(1, report.FirstRepairCoverage.ExcludedHistoriesByReason["first-review-unavailable"]);
        Assert.Equal(2, report.FirstRepairCoverage.ExcludedHistoriesByReason.Count);
        var unknown = report.FirstRepairCoverage.UnknownFindingsByReason;
        Assert.Equal(6, unknown["no-linked-disposition"]);
        Assert.Equal(1, unknown["missing-repair"]);
        Assert.Equal(1, unknown["interrupted-repair"]);
        Assert.Equal(1, unknown["unavailable-repair-review"]);
        Assert.Equal(1, unknown["ambiguous-link"]);
        Assert.Equal(5, unknown.Count);
        var cases = report.FirstRepairCoverage.Cases;
        Assert.Equal(13, cases.Count);
        Assert.Equal(new(run.Id, linkedTask, source.Row, source.Execution, 1, "unresolved", linkedPass, linked.Row, linked.Execution, 1),
            Assert.Single(cases, c => c.Disposition == "unresolved"));
        Assert.Equal(new(run.Id, linkedTask, source.Row, source.Execution, 2, "no-linked-disposition", linkedPass, linked.Row, linked.Execution, null),
            Assert.Single(cases, c => c.TaskNumber == linkedTask && c.FindingIndex == 2));
        Assert.Equal(new(run.Id, missingTask, missing.Row, missing.Execution, 0, "missing-repair", null, null, null, null),
            Assert.Single(cases, c => c.TaskNumber == missingTask));
        Assert.Equal(new(run.Id, stoppedTask, stopped.Row, stopped.Execution, 0, "interrupted-repair", interrupted, null, null, null),
            Assert.Single(cases, c => c.TaskNumber == stoppedTask));
        Assert.Equal(new(run.Id, unreadableTask, unreadableSource.Row, unreadableSource.Execution, 0, "unavailable-repair-review",
                unreadablePass, unreadable.Row, unreadable.Execution, null), Assert.Single(cases, c => c.TaskNumber == unreadableTask));
        Assert.Equal(new(run.Id, ambiguousTask, ambiguousSource.Row, ambiguousSource.Execution, 0, "ambiguous-link",
                ambiguousPass, ambiguous.Row, ambiguous.Execution, null), Assert.Single(cases, c => c.TaskNumber == ambiguousTask));
        Assert.Equal(new(run.Id, malformedTask, null, null, null, "first-review-unavailable", null, null, null, null),
            Assert.Single(cases, c => c.TaskNumber == malformedTask));
        Assert.Equal(new(run.Id, null, legacy.Row, null, null, "unattributed-review", null, null, null, null),
            Assert.Single(cases, c => c.TaskNumber is null));

        static void AssertBasis(ReliabilityReportDto report, int unresolved, int unknown, double? rate)
        {
            Assert.Equal(unresolved, report.RepairProgress.FirstRepairEvaluableFindings);
            Assert.Equal(unresolved, report.RepairProgress.FirstRepairUnresolvedFindings);
            Assert.Equal(unknown, report.RepairProgress.FirstRepairUnknownFindings);
            Assert.Equal(unresolved + unknown, report.RepairProgress.FirstRepairTraceableFindings);
            Assert.Equal(0, report.RepairProgress.FirstRepairResolvedFindings);
            Assert.Equal(rate, report.RepairProgress.FirstRepairResolutionRate);
        }

        ReviewFinding Recheck(long execution, int ordinal = 1) => must with
        {
            Origin = "unresolved",
            Recheck = new($"R{execution}-B{ordinal}", "PRIVATE-TRIGGER", "PRIVATE-FAILURE"),
        };

        async Task<int> TaskAsync() => Assert.Single(await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])])).Number;

        async Task<long> PassAsync(int task, int attempt, ExecutionState state = ExecutionState.Failed)
        {
            var x = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt, task);
            await factory.Store.FinishExecutionAsync(x.Id, state, 0, 0, null);
            return x.Id;
        }

        async Task<(long Row, long Execution)> VerdictAsync(int? task, int attempt, IReadOnlyList<ReviewFinding> findings, bool approved = false)
        {
            var x = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt, task);
            await factory.Store.FinishExecutionAsync(x.Id, ExecutionState.Succeeded, 0, 0, null);
            var row = await factory.Store.AddReviewAsync(run.Id, new Review(attempt, x.Id, approved, "PRIVATE-SUMMARY", [], findings, Task: task));
            await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", row,
                date.AddMinutes(++minute).ToString("O", CultureInfo.InvariantCulture));
            return (row, x.Id);
        }
    }

    [Theory]
    [InlineData("duplicate-first")]
    [InlineData("duplicate-next")]
    [InlineData("restart")]
    [InlineData("ordinary-failure")]
    [InlineData("unrelated-ordinary")]
    [InlineData("panel-same-execution")]
    public async Task First_repair_rejects_conflicting_execution_rows_and_interrupted_outer_passes(string scenario)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repair-contrast");
        var date = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        await SetFinishAsync(factory, run.Id, date);
        await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        var original = new ReviewFinding(RuleSeverity.Must, null, "PRIVATE-PATH", 1, "PRIVATE-FINDING", null);
        await PassAsync(1, "review rejected");
        var first = await ReviewAsync(1, original);
        var repair = await PassAsync(2, scenario == "restart" ? "factory restarted" : "review rejected");
        var next = await ReviewAsync(2, original with { Origin = "unresolved", Recheck = new($"R{first}-B1", "PRIVATE-TRIGGER", "PRIVATE-FAILURE") });
        if (scenario.StartsWith("duplicate-", StringComparison.Ordinal))
        {
            var execution = scenario == "duplicate-first" ? first : next;
            await factory.Store.AddReviewAsync(run.Id, new Review(scenario == "duplicate-first" ? 1 : 2,
                execution, true, "PRIVATE-APPROVAL", [], [], Task: null));
        }
        if (scenario == "unrelated-ordinary")
        {
            var other = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 2);
            await factory.Store.FinishExecutionAsync(other.Id, ExecutionState.Succeeded, 0, 0, null);
            await factory.Store.AddReviewAsync(run.Id, new Review(2, other.Id, true, "PRIVATE-APPROVAL", [], []));
        }
        if (scenario == "panel-same-execution")
            await factory.Store.AddReviewAsync(run.Id, new Review(2, next, true, "PRIVATE-PANEL", [], [])
                { Reviewer = "panel", Round = 1, Status = ReviewStatus.Pass });

        var report = await ReadAsync(factory, "?repo=repair-contrast");
        var coverage = report.FirstRepairCoverage;
        var evaluable = scenario is "ordinary-failure" or "unrelated-ordinary" or "panel-same-execution";
        Assert.Equal(evaluable ? 1 : 0, report.RepairProgress.FirstRepairEvaluableFindings);
        Assert.Equal(evaluable ? 1 : 0, report.RepairProgress.FirstRepairUnresolvedFindings);
        Assert.Equal(scenario is "duplicate-next" or "restart" ? 1 : 0, report.RepairProgress.FirstRepairUnknownFindings);
        if (scenario.StartsWith("duplicate-", StringComparison.Ordinal) || scenario == "unrelated-ordinary")
            Assert.Equal(1, coverage.ExcludedHistoriesByReason["unattributed-review"]);
        if (scenario == "duplicate-first")
            Assert.Equal(1, coverage.ExcludedHistoriesByReason["first-review-unavailable"]);
        else
        {
            var finding = Assert.Single(coverage.Cases, c => c.FindingIndex.HasValue);
            Assert.Equal(repair, finding.RepairExecutionId);
            Assert.Equal(scenario == "duplicate-next" ? "ambiguous-repair" : scenario == "restart" ? "interrupted-repair" : "unresolved",
                finding.Disposition);
            if (evaluable) Assert.Equal(next, finding.NextReviewExecutionId);
        }
        Assert.DoesNotContain("PRIVATE-", JsonSerializer.Serialize(coverage));

        async Task<long> PassAsync(int attempt, string error)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt, 1);
            await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, error);
            return execution.Id;
        }
        async Task<long> ReviewAsync(int attempt, ReviewFinding finding)
        {
            var execution = await factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt, 1);
            await factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            var row = await factory.Store.AddReviewAsync(run.Id, new Review(attempt, execution.Id, false, "PRIVATE-SUMMARY", [], [finding], Task: 1));
            await UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", row,
                date.AddMinutes(attempt).ToString("O", CultureInfo.InvariantCulture));
            return execution.Id;
        }
    }

    [Fact]
    public async Task Case_pages_sort_all_contributors_before_slicing_and_keep_current_marker_and_decision_count()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var first = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var second = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var third = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        foreach (var run in new[] { first, second, third }) await SetFinishAsync(factory, run.Id, finish);
        var reports = Assert.IsAssignableFrom<IExternalCompletionStore>(factory.Store);
        Assert.Equal(ExternalCompletionWriteResult.Changed, await reports.SetExternalCompletionAsync(first.Id, new(true, "initial")));
        Assert.Equal(ExternalCompletionWriteResult.Changed, await reports.SetExternalCompletionAsync(first.Id, new(true, "corrected")));
        Assert.Equal(ExternalCompletionWriteResult.Changed, await reports.SetExternalCompletionAsync(second.Id, new(true)));
        Assert.Equal(ExternalCompletionWriteResult.Changed, await reports.SetExternalCompletionAsync(second.Id, new(false)));
        // A retained report stays current on a succeeded run; the latest withdrawal is not a report.
        await factory.Store.SetRunStateAsync(first.Id, RunState.Queued);
        await factory.Store.SetRunStateAsync(first.Id, RunState.Running);
        await factory.Store.SetRunStateAsync(first.Id, RunState.Succeeded);
        await SetFinishAsync(factory, first.Id, finish);

        await factory.Store.AddTasksAsync(first.Id, 1, Enumerable.Repeat(new TaskDraft("Same title", "Task", [], []), 110).ToArray());
        await factory.Store.AddTasksAsync(second.Id, 1, [new("Two attempts", "Task", [], []), new("Tied", "Task", [], [])]);
        await factory.Store.AddTasksAsync(third.Id, 1, [new("Incomplete", "Task", [], []), new("Tied", "Task", [], [])]);
        for (var n = 1; n <= 110; n++) await factory.Store.AddExecutionAsync(first.Id, "implement", "implement", "m", 1, n);
        await factory.Store.AddExecutionAsync(second.Id, "implement", "implement", "m", 1, 1);
        await factory.Store.AddExecutionAsync(second.Id, "implement", "implement", "m", 2, 1);
        await factory.Store.AddExecutionAsync(second.Id, "implement", "implement", "m", 1, 2);
        await factory.Store.AddExecutionAsync(third.Id, "implement", "implement", "m", 0, 1);
        await factory.Store.AddExecutionAsync(third.Id, "implement", "implement", "m", 1, 2);
        await factory.Store.AddExecutionAsync(second.Id, "replan", "investigate", "m", 1, 1);
        var dispatch = await factory.Store.AddExecutionAsync(second.Id, "replan", "investigate", "m", 2, 1);
        await factory.Store.AddReplanAsync(second.Id, new Replan(1, 1, dispatch.Id, true, "Persisted decision", []));

        const string filter = "?repo=repo&model=m&since=2021-01-04&until=2021-01-04";
        const string attemptCases = filter + "&figure=AttemptsPerStartedTask";
        var tied = Enumerable.Range(1, 110).Select(n => new ReliabilityCaseTarget(first.Id, n));
        var expected = new[] { new ReliabilityCaseTarget(second.Id, 1), new ReliabilityCaseTarget(second.Id, 2) }
            .Concat(tied).Concat([new(third.Id, 2), new(third.Id, 1)]).ToArray();
        var page = await ReadCasesAsync(factory, attemptCases);
        Assert.Equal(114, page.TotalCases);
        Assert.Equal(50, page.Query.PageSize);
        Assert.Equal(expected[..50], page.Cases.Select(c => c.Target));
        Assert.Null(page.PreviousPage);
        Assert.Equal(1, page.Cases[0].ReplanDecisions);
        Assert.False(page.Cases[0].Reported);
        Assert.Equal("Failed", page.Cases[0].Outcome);
        Assert.True(page.Cases[2].Reported);
        Assert.Equal("Succeeded", page.Cases[2].Outcome);
        Assert.Equal(2, page.NextPage);
        var next = await ReadCasesAsync(factory, attemptCases + $"&page={page.NextPage}");
        Assert.Equal(1, next.PreviousPage);
        Assert.Equal(3, next.NextPage);
        Assert.Equal(expected[50..100], next.Cases.Select(c => c.Target));
        var last = await ReadCasesAsync(factory, attemptCases + $"&page={next.NextPage}");
        Assert.Equal(2, last.PreviousPage);
        Assert.Null(last.NextPage);
        Assert.Equal(expected[100..], last.Cases.Select(c => c.Target));
        Assert.Null(last.Cases[^1].Attempts);

        const string sorted = attemptCases + "&sort=AttemptsAscending&pageSize=500";
        var ascending = await ReadCasesAsync(factory, sorted);
        Assert.Equal(100, ascending.Query.PageSize);
        Assert.Equal(100, ascending.Cases.Count);
        Assert.Equal(new ReliabilityCaseTarget(second.Id, 2), ascending.Cases[0].Target);
        var ascendingLast = await ReadCasesAsync(factory, sorted + $"&page={ascending.NextPage}");
        Assert.Null(ascendingLast.NextPage);
        var ascendingExpected = expected.Skip(1).SkipLast(1).Concat([expected[0], expected[^1]]);
        Assert.Equal(ascendingExpected, ascending.Cases.Concat(ascendingLast.Cases).Select(c => c.Target));
        var outOfRange = await ReadCasesAsync(factory, sorted + "&page=2147483647");
        Assert.Empty(outOfRange.Cases);
        Assert.Equal(2, outOfRange.PreviousPage);
        Assert.Null(outOfRange.NextPage);

        var reported = await ReadCasesAsync(factory, filter + "&figure=Reported&isoYear=2021&isoWeek=1");
        Assert.Equal((await ReadAsync(factory, filter)).Total.Reported, reported.TotalCases);
        Assert.Equal(new ReliabilityCaseTarget(first.Id, null), Assert.Single(reported.Cases).Target);
    }

    [Theory]
    [InlineData("figure=Runs&since=bad")]
    [InlineData("figure=Runs&since=2021-01-04&until=2021-01-03")]
    [InlineData("figure=Runs&isoWeek=1")]
    [InlineData("figure=Runs&isoYear=2021&isoWeek=53")]
    [InlineData("figure=Runs&basis=Numerator")]
    [InlineData("figure=Runs&page=0")]
    [InlineData("figure=Runs&pageSize=-1")]
    [InlineData("figure=Runs&source=verify")]
    [InlineData("figure=999")]
    [InlineData("page=1")]
    public async Task Cases_reject_invalid_selectors_and_bounds(string filter)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        using var response = await factory.Http.GetAsync(PathToReport + "/cases?" + filter);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
    }

    internal static async Task<ReliabilityCasePageDto> ReadCasesAsync(TestFactory factory, string query) =>
        (await factory.Http.GetFromJsonAsync<ReliabilityCasePageDto>(PathToReport + "/cases" + query))!;

    private static async Task<IReadOnlyList<long>> ReadFeedbackIdsAsync(TestFactory factory, long runId)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(factory.Directory, "factory.db"), Pooling = false,
        }.ToString());
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT id FROM attempt_feedback WHERE run_id = $id ORDER BY id";
        cmd.Parameters.AddWithValue("$id", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var ids = new List<long>();
        while (await reader.ReadAsync()) ids.Add(reader.GetInt64(0));
        return ids;
    }

    private static void AssertRates(ReliabilityTaskRatesDto rates, ReliabilityRateDto attempts, ReliabilityRateDto acceptance)
    {
        Assert.Equal(attempts, rates.AttemptsPerStartedTask);
        Assert.Equal(acceptance, rates.FirstAttemptReviewAcceptance);
    }

    private static void AssertEmptyTaskMetrics(ReliabilityTaskMetricsDto metrics)
    {
        var empty = new ReliabilityRateDto(null, 0, 0, "started tasks", 0);
        AssertRates(metrics.AllStartedTasks, empty, empty);
        AssertRates(metrics.FinalReviewFixTasks, empty, empty);
        Assert.Equal(0, metrics.UnattributableExecutionRows);
    }

    private static void AssertEmpty(ReliabilityOutcomesDto outcomes) =>
        Assert.Equal(new ReliabilityOutcomesDto(0, 0, 0, 0, 0, 0, new(null, 0, 0, "runs", 0)), outcomes);

    internal static async Task<ReliabilityReportDto> ReadAsync(TestFactory factory, string filter = "") =>
        (await factory.Http.GetFromJsonAsync<ReliabilityReportDto>(PathToReport + filter))!;

    internal static Task SetFinishAsync(TestFactory factory, long runId, DateTimeOffset? finish) =>
        UpdateAsync(factory, "UPDATE runs SET finished_at = $value WHERE id = $id", runId, finish?.ToString("O", CultureInfo.InvariantCulture));

    internal static Task SetReviewTimeAsync(TestFactory factory, long reviewId, DateTimeOffset createdAt) =>
        UpdateAsync(factory, "UPDATE reviews SET created_at = $value WHERE id = $id", reviewId, createdAt.ToString("O", CultureInfo.InvariantCulture));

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
