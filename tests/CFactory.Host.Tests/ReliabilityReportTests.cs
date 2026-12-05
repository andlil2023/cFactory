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
        AssertRates(unbounded.TaskMetrics.AllStartedTasks, new(1, 2, 2, "started tasks", 0), new(null, 0, 0, "started tasks", 2));
        Assert.Null(unbounded.Legacy.Total.CostPerSucceededRun.Value);
        Assert.Equal(1, unbounded.Legacy.Total.PrCompleted);
        Assert.Equal(3600d, unbounded.Legacy.Total.ActiveTimeMedianSeconds.Value);
        Assert.Equal(0.5, unbounded.Legacy.Total.InterventionsPerRun.Value);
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
        await AddVerdictAsync(b, 1, false);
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
        await factory.Store.AddReviewAsync(c.Id, new Review(1, panel.Id, true, "Panel pass", [], [], Task: 1)
            { Reviewer = "acceptance", Round = 1, Status = ReviewStatus.Pass });
        var afterPanel = await ReadAsync(factory);
        Assert.Equal(baseline.TaskMetrics, afterPanel.TaskMetrics);
        Assert.Equal(baseline.Weeks[1].TaskMetrics, afterPanel.Weeks[1].TaskMetrics);
        var stoppedWeek = await ReadAsync(factory, "?since=2021-01-11&until=2021-01-11");
        Assert.Equal(afterPanel.Weeks[1].TaskMetrics, stoppedWeek.TaskMetrics);
        Assert.Equal(1, stoppedWeek.Total.Stopped);

        var duplicate = await AddVerdictAsync(a, 1, true);
        Assert.Equal(baseline.TaskMetrics, (await ReadAsync(factory)).TaskMetrics);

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
        var panelReview = Assert.Single((await reader.LoadReliabilityMetricsAsync(stopped)).Legacy.Reviews);
        Assert.Equal(panel.Id, panelReview.ExecutionId);
        Assert.Equal(ReviewStatus.Pass, panelReview.Status);

        await UpdateAsync(factory, setStatus, duplicate, null);
        await AddVerdictAsync(a, 1, false);
        var conflict = await ReadAsync(factory);
        AssertRates(conflict.TaskMetrics.AllStartedTasks, new(4d / 3, 4, 3, "started tasks", 0), new(0, 0, 1, "started tasks", 2));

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
        // Noninteger numeric literals remain REAL in these SQLite INTEGER-affinity columns.
        await UpdateAsync(factory, "UPDATE executions SET attempt = 1.5 WHERE id = $id", invalidAttempt.Id, null);
        await UpdateAsync(factory, "UPDATE executions SET task = 1.5 WHERE id = $id", invalidTask.Id, null);

        var report = await ReadAsync(factory);
        AssertRates(report.TaskMetrics.AllStartedTasks, new(null, 0, 1, "started tasks", 1), new(null, 0, 0, "started tasks", 1));
        Assert.Equal(1, report.TaskMetrics.UnattributableExecutionRows);
        Assert.Equal(report.TaskMetrics, Assert.Single(report.Weeks).TaskMetrics);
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
        await SetRecordAsync(record);
        var positive = await ExpectOutcomeAsync(1);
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

        async Task RejectExecutionMutationAsync(string column, string changed, string restored)
        {
            var sql = $"UPDATE executions SET {column} = $value WHERE id = $id";
            await UpdateAsync(factory, sql, review.Id, changed);
            await ExpectOutcomeAsync(0);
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
        Assert.Equal(new ReliabilityRepairMetricsDto(3, 1, 1, 1, 0, 3, 1, 0), before);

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
