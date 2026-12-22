using System.Globalization;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class ConvergenceReportTests
{
    [Theory]
    [InlineData("six-five-five-five", 15, 0, 3)]
    [InlineData("approval", 0, 0, 1)]
    [InlineData("equal-count-different-findings", 0, 5, 1)]
    [InlineData("same-prose-partial-repair", 5, 0, 1)]
    public async Task Persisted_review_recurrence_does_not_establish_unchanged_work(
        string scenario, int linked, int unknown, int repairs)
    {
        await using var h = await History.CreateAsync();
        var first = await h.ReviewAsync(1, scenario == "six-five-five-five" ? 6 : 5);
        var previous = first;
        var length = scenario == "six-five-five-five" ? 4 : 2;
        for (var attempt = 2; attempt <= length; attempt++)
            previous = await h.ReviewAsync(attempt, scenario == "approval" ? 0 : 5,
                scenario == "equal-count-different-findings" ? null : previous, approved: scenario == "approval");

        var report = await h.ReadAsync();
        Assert.Equal(linked, report.Convergence.LinkedRecurringFindings);
        Assert.Equal(unknown, report.Convergence.UnknownRecurrenceFindings);
        Assert.Equal(0, report.Convergence.ExcludedRecurrenceReviews);
        Assert.Equal(repairs, report.Convergence.RepairAttempts);
        Assert.Equal(repairs, report.Convergence.UnknownRepairAttempts);
        Assert.Equal(0, report.Convergence.UnchangedCandidateAttempts);
        Assert.Equal(0, report.Convergence.ChangedCandidateAttempts);
        Assert.Equal(linked + unknown, report.Convergence.RecurrenceCases.Count);
        foreach (var row in report.Convergence.RecurrenceCases.Where(c => c.Disposition == "linked-recurrence"))
        {
            Assert.Equal(h.Run.Id, row.RunId);
            Assert.Equal(1, row.TaskNumber);
            Assert.NotNull(row.PriorReviewId);
            Assert.NotNull(row.PriorReviewExecutionId);
            Assert.Equal(row.FindingIndex, row.PriorFindingIndex);
            Assert.True(row.ReviewExecutionId > row.PriorReviewExecutionId);
        }
        if (scenario == "approval")
        {
            Assert.Equal(5, report.RepairProgress.FirstRepairUnknownFindings);
            Assert.Null(report.RepairProgress.FirstRepairResolutionRate); // Approval did not resolve individual blockers.
        }
        await AssertOfflineAsync(h, report);
    }

    [Theory]
    [InlineData("blocked", 1, 0, 2)]
    [InlineData("unfinished", 1, 0, 2)]
    [InlineData("changed-candidate", 0, 1, 2)]
    [InlineData("incomplete-open-set", 0, 0, 2)]
    [InlineData("missing-snapshot", 0, 0, 2)]
    [InlineData("correction-reservation", 1, 0, 2)]
    [InlineData("intervening-rejection", 0, 0, 2)]
    [InlineData("reused-attempt", 0, 0, 3)]
    [InlineData("restart", 0, 0, 2)]
    [InlineData("wrong-source", 0, 0, 2)]
    [InlineData("sql-attempt-mismatch", 0, 0, 2)]
    [InlineData("sql-attempt-invalid", 0, 0, 2)]
    [InlineData("json-attempt-mismatch", 0, 0, 2)]
    [InlineData("mismatched-reservation", 0, 0, 2)]
    [InlineData("invalid-task-noise", 1, 0, 2)]
    public async Task Persisted_candidate_pairs_require_complete_bound_adjacent_evidence(
        string scenario, int unchanged, int changed, int repairs)
    {
        await using var h = await History.CreateAsync();
        var source = await h.ReviewAsync(1, 2);
        var prior = await h.OuterAsync(2);
        await h.HandoffAsync(2, source, "PRIVATE-CANDIDATE-A", scenario == "incomplete-open-set" ? 1 : 2,
            unfinished: scenario == "unfinished");
        if (scenario == "reused-attempt") await h.OuterAsync(2);
        if (scenario == "intervening-rejection")
            await h.Factory.Store.AddFeedbackAsync(h.Run.Id, "implement", AttemptFeedback.Create(2, "verify", "failed", "PRIVATE-VERIFY", "", []), 1);
        var current = await h.OuterAsync(3, scenario == "restart" ? "factory restarted" : "handoff rejected");
        if (scenario is "correction-reservation" or "mismatched-reservation" or "invalid-task-noise")
        {
            await h.Factory.Store.AddFeedbackAsync(h.Run.Id, "implement", AttemptFeedback.Create(3,
                "task-review-handoff", "handoff-correction-requested", "PRIVATE-CORRECTION", "", []) with { ReviewExecutionId = source.Execution }, 1);
            if (scenario == "mismatched-reservation")
                await h.SqlAsync("UPDATE attempt_feedback SET attempt=4 WHERE run_id=$id AND attempt=3", h.Run.Id);
            if (scenario == "invalid-task-noise")
                await h.SqlAsync("UPDATE attempt_feedback SET task=1.5 WHERE run_id=$id AND attempt=3", h.Run.Id);
        }
        await h.HandoffAsync(3, source with { Execution = scenario == "wrong-source" ? source.Execution + 1000 : source.Execution },
            scenario == "missing-snapshot" ? null : scenario == "changed-candidate" ? "PRIVATE-CANDIDATE-B" : "PRIVATE-CANDIDATE-A",
            scenario == "incomplete-open-set" ? 1 : 2, unfinished: scenario == "unfinished",
            comparison: scenario == "unfinished" ? null : scenario == "changed-candidate" ? "changed" : "unchanged");
        if (scenario is "sql-attempt-mismatch" or "sql-attempt-invalid")
            await h.SqlAsync("UPDATE attempt_feedback SET attempt=$value WHERE run_id=$id AND attempt=3", h.Run.Id,
                ("$value", scenario == "sql-attempt-mismatch" ? "4" : "3.5"));
        if (scenario == "json-attempt-mismatch")
            await h.SqlAsync("UPDATE attempt_feedback SET json=json_set(json,'$.attempt',4) WHERE run_id=$id AND attempt=3", h.Run.Id);

        var report = await h.ReadAsync();
        var c = report.Convergence;
        Assert.Equal(0, c.LinkedRecurringFindings);
        Assert.Equal(0, c.UnknownRecurrenceFindings);
        Assert.Equal(repairs, c.RepairAttempts);
        Assert.Equal(unchanged, c.UnchangedCandidateAttempts);
        Assert.Equal(changed, c.ChangedCandidateAttempts);
        Assert.Equal(repairs - unchanged - changed, c.UnknownRepairAttempts);
        Assert.Equal(c.UnknownRepairAttempts, c.UnknownRepairsByReason.Values.Sum());
        Assert.Equal(repairs, c.RepairCases.Count);
        var observed = Assert.Single(c.RepairCases, row => row.ExecutionId == current);
        Assert.Equal(h.Run.Id, observed.RunId);
        Assert.Equal(1, observed.TaskNumber);
        if (unchanged + changed > 0)
        {
            Assert.Equal(prior, observed.PriorExecutionId);
            Assert.Equal(source.Execution, observed.SourceReviewExecutionId);
            Assert.NotNull(observed.FeedbackId);
            Assert.NotNull(observed.PriorFeedbackId);
            Assert.Equal(unchanged == 1 ? "unchanged-candidate" : "changed-candidate", observed.Disposition);
        }
        await AssertOfflineAsync(h, report);
    }

    [Theory]
    [InlineData("duplicate-source", 2, 2)]
    [InlineData("duplicate-current", 0, 2)]
    [InlineData("unreadable-middle", 2, 1)]
    [InlineData("missing-review-dispatch", 2, 0)]
    public async Task Persisted_unknown_review_barriers_are_not_skipped(string scenario, int unknown, int excluded)
    {
        await using var h = await History.CreateAsync();
        var first = await h.ReviewAsync(1, 2);
        Source current;
        if (scenario == "missing-review-dispatch")
        {
            await h.OuterAsync(2);
            var missing = await h.Factory.Store.AddExecutionAsync(h.Run.Id, "review", "review", "m", 2, 1);
            await h.Factory.Store.FinishExecutionAsync(missing.Id, ExecutionState.Succeeded, 0, 0, null);
            current = await h.ReviewAsync(3, 2, first);
        }
        else
        {
            current = await h.ReviewAsync(2, 2, first);
            if (scenario == "unreadable-middle")
            {
                await h.SqlAsync("UPDATE reviews SET findings=$value WHERE id=$id", current.Row, ("$value", "not-json"));
                current = await h.ReviewAsync(3, 2, first); // Linking past the unreadable review must not succeed.
            }
            else
                await h.Factory.Store.AddReviewAsync(h.Run.Id, new Review(scenario == "duplicate-source" ? 1 : 2,
                    scenario == "duplicate-source" ? first.Execution : current.Execution, true, "PRIVATE-CONFLICT", [], []));
        }
        var report = await h.ReadAsync();
        Assert.Equal(0, report.Convergence.LinkedRecurringFindings);
        Assert.Equal(unknown, report.Convergence.UnknownRecurrenceFindings);
        Assert.Equal(excluded, report.Convergence.ExcludedRecurrenceReviews);
        Assert.Equal(0, report.Convergence.UnchangedCandidateAttempts);
        Assert.Equal(report.Convergence.RepairAttempts, report.Convergence.UnknownRepairAttempts);
        Assert.Equal(excluded, report.Convergence.ExcludedReviewsByReason.Values.Sum());
        await AssertOfflineAsync(h, report);
    }

    [Fact]
    public async Task Review_created_before_its_execution_finishes_is_valid_recurrence_evidence()
    {
        await using var h = await History.CreateAsync();
        var first = await h.ReviewAsync(1, 1);
        await h.ReviewAsync(2, 1, first);
        var executions = await h.Factory.Store.ListExecutionsAsync(h.Run.Id);
        foreach (var review in await h.Factory.Store.ListReviewsAsync(h.Run.Id))
        {
            var execution = Assert.Single(executions, e => e.Id == review.ExecutionId);
            Assert.True(review.At >= execution.StartedAt && review.At < execution.FinishedAt);
        }
        var report = await h.ReadAsync();
        Assert.Equal(1, report.Convergence.LinkedRecurringFindings);
        Assert.Equal(0, report.Convergence.ExcludedRecurrenceReviews);
        await AssertOfflineAsync(h, report);
    }

    [Fact]
    public async Task Legacy_repair_without_source_is_unknown_in_both_consumers()
    {
        await using var h = await History.CreateAsync();
        await h.OuterAsync(2);
        var report = await h.ReadAsync();
        Assert.Equal(1, report.Convergence.RepairAttempts);
        Assert.Equal(1, report.Convergence.UnknownRepairAttempts);
        Assert.Equal(1, report.Convergence.UnknownRepairsByReason["missing-source-review"]);
        Assert.Equal(0, report.Convergence.LinkedRecurringFindings);
        await AssertOfflineAsync(h, report);
    }

    [Fact]
    public async Task Empty_cohort_preserves_empty_convergence_and_unavailable_legacy_rates()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var report = await ReliabilityReportTests.ReadAsync(factory, "?repo=not-present");
        Assert.Equal(0, report.Convergence.LinkedRecurringFindings);
        Assert.Equal(0, report.Convergence.RepairAttempts);
        Assert.Empty(report.Convergence.RecurrenceCases);
        Assert.Empty(report.Convergence.RepairCases);
        Assert.Empty(report.Convergence.UnknownRepairsByReason);
        Assert.Null(report.RepairProgress.FirstRepairResolutionRate);
    }

    private static async Task AssertOfflineAsync(History h, ReliabilityReportDto report)
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var stdout = new List<string>();
        var stderr = new List<string>();
        var runner = new ProcessCommandRunner();
        var result = await runner.RunSeparatedAsync(new CommandRequest(OperatingSystem.IsWindows() ? "python" : "python3",
            ["scripts/run_reliability.py", Path.Combine(h.Factory.Directory, "factory.db"), "--runs", $"[{h.Run.Id}]"],
            root, TimeSpan.FromMinutes(2)), line => { stdout.Add(line); return Task.CompletedTask; },
            line => { stderr.Add(line); return Task.CompletedTask; }, CancellationToken.None);
        Assert.False(result.TimedOut);
        Assert.True(result.ExitCode == 0, string.Join("\n", stderr));
        using var offline = JsonDocument.Parse(string.Join("\n", stdout));
        var c = offline.RootElement.GetProperty("convergence");
        var actual = report.Convergence;
        Assert.Equal(actual.LinkedRecurringFindings, c.GetProperty("linked_recurring_findings").GetInt32());
        Assert.Equal(actual.UnknownRecurrenceFindings, c.GetProperty("unknown_recurrence_findings").GetInt32());
        Assert.Equal(actual.ExcludedRecurrenceReviews, c.GetProperty("excluded_recurrence_reviews").GetInt32());
        Assert.Equal(actual.RepairAttempts, c.GetProperty("repair_attempts").GetInt32());
        Assert.Equal(actual.UnchangedCandidateAttempts, c.GetProperty("unchanged_candidate_attempts").GetInt32());
        Assert.Equal(actual.ChangedCandidateAttempts, c.GetProperty("changed_candidate_attempts").GetInt32());
        Assert.Equal(actual.UnknownRepairAttempts, c.GetProperty("unknown_repair_attempts").GetInt32());
        Reasons(actual.UnknownRecurrenceByReason, c.GetProperty("unknown_recurrence_by_reason"));
        Reasons(actual.ExcludedReviewsByReason, c.GetProperty("excluded_reviews_by_reason"));
        Reasons(actual.UnknownRepairsByReason, c.GetProperty("unknown_repairs_by_reason"));
        var cases = offline.RootElement.GetProperty("runs")[0].GetProperty("convergence_cases");
        Assert.Equal(actual.TotalRecurrenceCases, cases.GetProperty("recurrence_cases").GetArrayLength());
        Assert.Equal(actual.RepairAttempts, cases.GetProperty("repair_cases").GetArrayLength());
        var payload = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("PRIVATE-", payload);
        Assert.DoesNotContain("PRIVATE-", cases.GetRawText());

        static void Reasons(IReadOnlyDictionary<string, int> expected, JsonElement values) =>
            Assert.Equal(expected.OrderBy(p => p.Key), values.EnumerateObject()
                .Select(p => new KeyValuePair<string, int>(p.Name, p.Value.GetInt32())).OrderBy(p => p.Key));
    }

    internal sealed record Source(long Row, long Execution);

    internal sealed class History(TestFactory factory, Run run) : IAsyncDisposable
    {
        public TestFactory Factory { get; } = factory;
        public Run Run { get; } = run;
        private static readonly DateTimeOffset Epoch = new(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        public static async Task<History> CreateAsync()
        {
            var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
            var run = await factory.SeedRunAsync(RunState.Failed, repo: "convergence");
            await ReliabilityReportTests.SetFinishAsync(factory, run.Id, Epoch.AddDays(1));
            await factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
            return new(factory, run);
        }
        public Task<ReliabilityReportDto> ReadAsync() => ReliabilityReportTests.ReadAsync(Factory, "?repo=convergence");
        public async Task<long> OuterAsync(int attempt, string error = "review rejected")
        {
            var execution = await Factory.Store.AddExecutionAsync(Run.Id, "implement", "implement", "m", attempt, 1);
            await Factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, error);
            await ExecutionTimesAsync(execution.Id, attempt, 0, 50);
            return execution.Id;
        }
        public async Task<Source> ReviewAsync(int attempt, int blockers, Source? previous = null, bool approved = false)
        {
            await OuterAsync(attempt);
            var execution = await Factory.Store.AddExecutionAsync(Run.Id, "review", "review", "m", attempt, 1);
            var findings = Enumerable.Range(1, blockers).Select(i => new ReviewFinding(RuleSeverity.Must, null,
                "PRIVATE-PATH", 1, "PRIVATE-FINDING", null, Origin: previous is null ? null : "unresolved")
            {
                Recheck = previous is null ? null : new($"R{previous.Execution}-B{i}", "PRIVATE-TRIGGER", "PRIVATE-FAILURE"),
            }).ToArray();
            var row = await Factory.Store.AddReviewAsync(Run.Id, new Review(attempt, execution.Id, approved,
                "PRIVATE-SUMMARY", [], findings, Task: 1));
            Assert.Equal(ExecutionState.Running, Assert.Single(await Factory.Store.ListExecutionsAsync(Run.Id), e => e.Id == execution.Id).State);
            await Factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            await ExecutionTimesAsync(execution.Id, attempt, 10, 20);
            await SqlAsync("UPDATE reviews SET created_at=$time WHERE id=$id", row,
                ("$time", Epoch.AddMinutes(attempt).AddSeconds(19).ToString("O", CultureInfo.InvariantCulture)));
            if (!approved)
                await Factory.Store.AddFeedbackAsync(Run.Id, "implement", AttemptFeedback.Create(attempt,
                    ReviewFeedback.Source, ReviewFeedback.Reason, "PRIVATE-REJECTION", "", []) with { ReviewExecutionId = execution.Id }, 1);
            return new(row, execution.Id);
        }
        public Task HandoffAsync(int attempt, Source source, string? tree, int count, bool unfinished = false, string? comparison = null)
        {
            var ids = Enumerable.Range(1, count).Select(i => $"R{source.Execution}-B{i}").ToArray();
            return Factory.Store.AddFeedbackAsync(Run.Id, "implement", AttemptFeedback.Create(attempt, "task-review-handoff",
                unfinished ? "unfinished-handoff" : "blocked-handoff", "PRIVATE-HANDOFF", "PRIVATE-DETAILS", []) with
            {
                ReviewExecutionId = source.Execution, BlockedCandidateTree = tree,
                BlockedIds = unfinished ? null : ids, UnfinishedIds = unfinished ? ids : null,
                BlockedComparison = comparison, BlockedRepairDelta = comparison == "changed" ? "PRIVATE-DIFF" : null,
            }, 1);
        }
        private Task ExecutionTimesAsync(long id, int attempt, int start, int end) => SqlAsync(
            "UPDATE executions SET started_at=$start, finished_at=$end WHERE id=$id", id,
            ("$start", Epoch.AddMinutes(attempt).AddSeconds(start).ToString("O", CultureInfo.InvariantCulture)),
            ("$end", Epoch.AddMinutes(attempt).AddSeconds(end).ToString("O", CultureInfo.InvariantCulture)));
        internal async Task SqlAsync(string sql, long id, params (string Key, string Value)[] values)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(Factory.Directory, "factory.db"), Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$id", id);
            foreach (var value in values) command.Parameters.AddWithValue(value.Key, value.Value);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }
}
