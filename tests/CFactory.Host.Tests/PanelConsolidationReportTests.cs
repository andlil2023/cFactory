using System.Globalization;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class PanelConsolidationReportTests
{
    [Theory]
    [InlineData("matching", 2, 1, 1, 1, 0)]
    [InlineData("different-decision-text", 2, 1, 1, 1, 0)]
    [InlineData("separate-assignments", 2, 2, 0, 2, 0)]
    [InlineData("distinct-cases-shared-test", 2, 2, 0, 1, 0)]
    [InlineData("unstructured", 0, 0, 0, 1, 0)]
    [InlineData("partial-anchors", 0, 0, 0, 1, 0)]
    [InlineData("copied-replacement", 2, 1, 1, 1, 1)]
    [InlineData("same-reviewer", 2, 2, 0, 1, 0)]
    public async Task Persisted_grouping_distinguishes_supported_overlap_from_coassignment(
        string scenario, int supported, int groups, int reduction, int assignedGroups, int copies)
    {
        await using var h = await History.CreateAsync();
        var firstFinding = Finding("PRIVATE-CASE");
        var secondFinding = Finding(scenario == "distinct-cases-shared-test" ? "PRIVATE-DIFFERENT-CASE" : "PRIVATE-CASE");
        if (scenario == "unstructured")
        {
            firstFinding = firstFinding with { Fix = "PRIVATE-LOOSE-GUIDANCE" };
            secondFinding = secondFinding with { Fix = "PRIVATE-LOOSE-GUIDANCE" };
        }
        if (scenario == "partial-anchors")
        {
            firstFinding = firstFinding with { Fix = "Decision rule: private\nCase: PRIVATE-CASE\nExpected: PRIVATE-EXPECTED" };
            secondFinding = secondFinding with { Fix = firstFinding.Fix };
        }
        if (scenario == "different-decision-text")
            secondFinding = secondFinding with { Fix = secondFinding.Fix!.Replace("PRIVATE-RULE", "PRIVATE-OTHER-RULE", StringComparison.Ordinal) };
        var alice = await h.PanelAsync("alice", 1, scenario == "same-reviewer" ? [firstFinding, secondFinding] : [firstFinding]);
        var bob = scenario == "same-reviewer" ? alice : await h.PanelAsync("bob", 1, [secondFinding]);
        var refs = new[] { $"{alice.Row}:0", $"{bob.Row}:{(scenario == "same-reviewer" ? 1 : 0)}" };
        var context = await h.PanelAsync("acceptance", 1, [], criteria: [new("AC1", false, "PRIVATE-UNMET")]);
        var contexts = new[] { $"{context.Row}:criterion:AC1" };
        if (scenario == "separate-assignments")
        {
            await h.AssignmentAsync(1, [refs[0]], contexts);
            await h.AssignmentAsync(1, [refs[1]], contexts);
        }
        else
        {
            var task = await h.AssignmentAsync(1, refs, contexts);
            if (scenario == "copied-replacement")
            {
                await h.SqlAsync("UPDATE tasks SET state='Replaced' WHERE run_id=$run AND number=$task", ("$task", task));
                await h.AssignmentAsync(1, refs.Reverse().ToArray(), contexts);
            }
        }
        var report = await h.ReadAsync();
        var p = report.PanelConsolidation;
        Assert.Equal(2, p.SourceFindings);
        Assert.Equal(2, p.MappedSourceFindings);
        Assert.Equal(supported, p.SupportedSourceFindings);
        Assert.Equal(groups, p.SupportedGroups);
        Assert.Equal(reduction, p.SourceReduction);
        Assert.Equal(reduction == 0 ? 0 : 1, p.ConsolidatedGroups);
        Assert.Equal(reduction == 0 ? 0 : 2, p.ConsolidatedSourceFindings);
        Assert.Equal(0, p.UnknownMappingFindings);
        Assert.Equal(2 - supported, p.UnknownGroupingFindings);
        Assert.Equal(assignedGroups, p.DistinctAssignedGroups);
        Assert.Equal(copies, p.RepeatedAssignmentRows);
        Assert.Equal(assignedGroups + copies, p.AssignmentRows);
        Assert.Equal(0, p.InvalidAssignments);
        Assert.Equal(0, p.ExcludedPanelReviews);
        Assert.Equal(supported == 0 ? null : (double?)reduction / supported, p.ConsolidationRate);
        Assert.Equal(new[] { (alice.Row, 0), (bob.Row, scenario == "same-reviewer" ? 1 : 0) }.OrderBy(x => x.Item1).ThenBy(x => x.Item2),
            p.Cases.Select(c => (c.ReviewId, c.FindingIndex!.Value)).OrderBy(x => x.Item1).ThenBy(x => x.Item2));
        if (reduction > 0) Assert.All(p.Cases, row => { Assert.Equal(alice.Row, row.GroupReviewId); Assert.Equal(0, row.GroupFindingIndex); });
        await AssertOfflineAsync(h, report);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Overlapping_nonidentical_assignments_are_unknown_not_union_groups(int copies)
    {
        await using var h = await History.CreateAsync();
        var sources = new List<Source>();
        foreach (var reviewer in new[] { "alice", "bob", "carol" }) sources.Add(await h.PanelAsync(reviewer, 1, [Finding()]));
        var first = new[] { $"{sources[0].Row}:0", $"{sources[1].Row}:0" };
        await h.AssignmentAsync(1, first);
        await h.AssignmentAsync(1, [$"{sources[1].Row}:0", $"{sources[2].Row}:0"]);
        if (copies != 0) await h.AssignmentAsync(1, first);
        var report = await h.ReadAsync();
        var p = report.PanelConsolidation;
        Assert.Equal(3, p.SourceFindings);
        Assert.Equal(0, p.MappedSourceFindings);
        Assert.Equal(3, p.UnknownMappingFindings);
        Assert.Equal(3, p.UnknownMappingByReason["ambiguous-assignment"]);
        Assert.Equal(0, p.SourceReduction);
        Assert.Equal(0, p.DistinctAssignedGroups);
        Assert.Equal(copies, p.RepeatedAssignmentRows);
        Assert.Equal(0, p.InvalidAssignments);
        Assert.Null(p.ConsolidationRate);
        await AssertOfflineAsync(h, report);
    }

    [Theory]
    [InlineData("duplicate-reference", 2, 0)]
    [InlineData("malformed-json", 2, 0)]
    [InlineData("null-member", 2, 0)]
    [InlineData("noncanonical-reference", 2, 0)]
    [InlineData("criterion-reference", 2, 0)]
    [InlineData("wrong-round", 2, 0)]
    [InlineData("foreign-run", 2, 0)]
    [InlineData("wrong-stage", 1, 1)]
    [InlineData("duplicate-reviewer", 1, 2)]
    [InlineData("conflicting-execution", 1, 1)]
    [InlineData("fractional-round", 2, 0)]
    public async Task Invalid_persisted_mapping_preserves_unknowns_without_counting_a_subset(
        string scenario, int sources, int excluded)
    {
        await using var h = await History.CreateAsync();
        var alice = await h.PanelAsync("alice", 1, [Finding()]);
        var bob = await h.PanelAsync("bob", 1, [Finding()]);
        string[] refs = [$"{alice.Row}:0", $"{bob.Row}:0"];
        if (scenario == "duplicate-reference") refs = [refs[0], refs[0], refs[1]];
        if (scenario == "noncanonical-reference") refs = [" " + refs[0], refs[1]];
        if (scenario == "criterion-reference") refs = [$"{alice.Row}:criterion:AC1", refs[1]];
        if (scenario == "foreign-run")
        {
            var foreign = await h.Factory.SeedRunAsync(RunState.Failed, repo: "PRIVATE-OTHER-REPO");
            var other = await h.PanelAsync("foreign", 1, [Finding()], runId: foreign.Id);
            refs = [$"{other.Row}:0", refs[1]];
        }
        var task = await h.AssignmentAsync(scenario == "wrong-round" ? 2 : 1, refs);
        if (scenario is "malformed-json" or "null-member")
            await h.SqlAsync("UPDATE panel_repair_assignments SET findings=$value WHERE run_id=$run AND task_number=$task",
                ("$task", task), ("$value", scenario == "malformed-json" ? "PRIVATE-NOT-JSON" : "[null]"));
        if (scenario == "wrong-stage")
            await h.SqlAsync("UPDATE executions SET stage='review:alice#2' WHERE id=$id AND run_id=$run", ("$id", alice.Execution));
        if (scenario == "duplicate-reviewer") await h.PanelAsync("ALICE", 1, [Finding()]);
        if (scenario == "conflicting-execution")
            await h.Factory.Store.AddReviewAsync(h.Run.Id, new Review(1, alice.Execution, true, "PRIVATE-CONFLICT", [], []));
        if (scenario == "fractional-round")
            await h.SqlAsync("UPDATE tasks SET fix_round=1.5 WHERE run_id=$run AND number=$task", ("$task", task));
        var report = await h.ReadAsync();
        var p = report.PanelConsolidation;
        Assert.Equal(sources, p.SourceFindings);
        Assert.Equal(excluded, p.ExcludedPanelReviews);
        Assert.Equal(0, p.MappedSourceFindings);
        Assert.Equal(sources, p.UnknownMappingFindings);
        Assert.Equal(1, p.InvalidAssignments);
        Assert.Equal(0, p.SourceReduction);
        Assert.Equal(0, p.DistinctAssignedGroups);
        Assert.Null(p.ConsolidationRate);
        Assert.NotEmpty(p.AssignmentIssues);
        await AssertOfflineAsync(h, report);
    }

    [Fact]
    public async Task Verdict_written_while_execution_running_maps_after_completion()
    {
        await using var h = await History.CreateAsync();
        var alice = await h.PanelAsync("alice", 1, [Finding()]);
        var bob = await h.PanelAsync("bob", 1, [Finding()]);
        await h.AssignmentAsync(1, [$"{alice.Row}:0", $"{bob.Row}:0"]);
        var reviews = await h.Factory.Store.ListReviewsAsync(h.Run.Id);
        var executions = await h.Factory.Store.ListExecutionsAsync(h.Run.Id);
        Assert.All(reviews, review =>
        {
            var execution = Assert.Single(executions, e => e.Id == review.ExecutionId);
            Assert.True(review.At >= execution.StartedAt && review.At < execution.FinishedAt);
        });
        var report = await h.ReadAsync();
        Assert.Equal(2, report.PanelConsolidation.MappedSourceFindings);
        Assert.Equal(1, report.PanelConsolidation.SourceReduction);
        Assert.Equal(0, report.PanelConsolidation.ExcludedPanelReviews);
        await AssertOfflineAsync(h, report);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Absent_assignments_are_distinct_from_unavailable_legacy_evidence(bool legacy, int unavailable)
    {
        await using var h = await History.CreateAsync();
        await h.PanelAsync("alice", 1, [Finding()]);
        await h.PanelAsync("bob", 1, [Finding()]);
        if (legacy) await h.SqlAsync("DROP TABLE panel_repair_assignments");
        var report = await h.ReadAsync();
        Assert.Equal(2, report.PanelConsolidation.SourceFindings);
        Assert.Equal(2, report.PanelConsolidation.UnknownMappingFindings);
        Assert.Equal(unavailable, report.PanelConsolidation.UnavailableAssignmentRuns);
        Assert.Equal(0, report.PanelConsolidation.AssignmentRows);
        Assert.Null(report.PanelConsolidation.ConsolidationRate);
        await AssertOfflineAsync(h, report);
    }

    [Fact]
    public async Task Criterion_context_only_is_not_a_finding_group_and_empty_selection_has_no_rate()
    {
        await using var h = await History.CreateAsync();
        var source = await h.PanelAsync("alice", 1, [Finding()]);
        await h.AssignmentAsync(1, [], [$"{source.Row}:criterion:AC1"]);
        var report = await h.ReadAsync();
        Assert.Equal(1, report.PanelConsolidation.SourceFindings);
        Assert.Equal(1, report.PanelConsolidation.ContextOnlyAssignments);
        Assert.Equal(0, report.PanelConsolidation.InvalidAssignments);
        Assert.Equal(0, report.PanelConsolidation.DistinctAssignedGroups);
        Assert.Equal(1, report.PanelConsolidation.UnknownMappingFindings);
        await AssertOfflineAsync(h, report);
        var empty = await ReliabilityReportTests.ReadAsync(h.Factory, "?repo=not-present");
        Assert.Equal(0, empty.PanelConsolidation.SourceFindings);
        Assert.Null(empty.PanelConsolidation.ConsolidationRate);
        Assert.Empty(empty.PanelConsolidation.Cases);
        Assert.Empty(empty.PanelConsolidation.AssignmentIssues);
        await AssertOfflineAsync(h, empty, emptySelection: true);
    }

    internal static ReviewFinding Finding(string trigger = "PRIVATE-CASE") => new(RuleSeverity.Must, "R1", "PRIVATE-PATH", 1,
        "PRIVATE-FINDING", $"Decision rule: PRIVATE-RULE\nCase: {trigger}; Expected: PRIVATE-EXPECTED; Proof target: PRIVATE-TARGET; Proof boundary: PRIVATE-BOUNDARY",
        Criterion: "AC1") { RepairTest = "PRIVATE-TEST" };

    private static async Task AssertOfflineAsync(History h, ReliabilityReportDto report, bool emptySelection = false)
    {
        var stdout = new List<string>();
        var stderr = new List<string>();
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        var result = await new ProcessCommandRunner().RunSeparatedAsync(new CommandRequest(OperatingSystem.IsWindows() ? "python" : "python3",
            ["scripts/run_reliability.py", Path.Combine(h.Factory.Directory, "factory.db"), "--runs", emptySelection ? "[]" : $"[{h.Run.Id}]"],
            root, TimeSpan.FromMinutes(2)), line => { stdout.Add(line); return Task.CompletedTask; },
            line => { stderr.Add(line); return Task.CompletedTask; }, CancellationToken.None);
        Assert.False(result.TimedOut);
        Assert.True(result.ExitCode == 0, string.Join("\n", stderr));
        using var offline = JsonDocument.Parse(string.Join("\n", stdout));
        var expected = JsonSerializer.SerializeToElement(report.PanelConsolidation);
        var actual = offline.RootElement.GetProperty("panel_consolidation");
        foreach (var property in expected.EnumerateObject())
        {
            if (property.Name is "Cases" or "AssignmentIssues" or "TotalFindingCases" or "TotalAssignmentIssues" or "CasesTruncated" or "AssignmentIssuesTruncated") continue;
            var snake = string.Concat(property.Name.Select((c, i) => char.IsUpper(c) ? (i == 0 ? "" : "_") + char.ToLowerInvariant(c) : c.ToString()));
            var value = actual.GetProperty(snake);
            if (property.Value.ValueKind == JsonValueKind.Object)
                Assert.Equal(property.Value.EnumerateObject().Select(p => (p.Name, p.Value.GetInt32())).OrderBy(p => p.Name),
                    value.EnumerateObject().Select(p => (p.Name, p.Value.GetInt32())).OrderBy(p => p.Name));
            else if (property.Value.ValueKind == JsonValueKind.Null) Assert.Equal(JsonValueKind.Null, value.ValueKind);
            else if (property.Name == "ConsolidationRate") Assert.Equal(property.Value.GetDouble(), value.GetDouble());
            else Assert.Equal(property.Value.GetInt32(), value.GetInt32());
        }
        var payload = JsonSerializer.Serialize(report.PanelConsolidation);
        Assert.DoesNotContain("PRIVATE-", payload);
        if (!emptySelection)
        {
            var observations = offline.RootElement.GetProperty("runs")[0].GetProperty("panel_consolidation_cases");
            Assert.Equal(report.PanelConsolidation.TotalFindingCases, observations.GetProperty("cases").GetArrayLength());
            Assert.Equal(report.PanelConsolidation.TotalAssignmentIssues, observations.GetProperty("assignment_issues").GetArrayLength());
            Assert.DoesNotContain("PRIVATE-", observations.GetRawText());
        }
    }

    internal sealed record Source(long Row, long Execution);

    internal sealed class History(TestFactory factory, Run run) : IAsyncDisposable
    {
        public TestFactory Factory { get; } = factory;
        public Run Run { get; } = run;
        private int _clock;
        private static readonly DateTimeOffset Epoch = new(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        public static async Task<History> CreateAsync()
        {
            var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
            var run = await factory.SeedRunAsync(RunState.Failed, repo: "panel-consolidation");
            await ReliabilityReportTests.SetFinishAsync(factory, run.Id, Epoch.AddDays(1));
            return new(factory, run);
        }
        public Task<ReliabilityReportDto> ReadAsync() => ReliabilityReportTests.ReadAsync(Factory, "?repo=panel-consolidation");
        public async Task<Source> PanelAsync(string reviewer, int round, IReadOnlyList<ReviewFinding> findings,
            IReadOnlyList<CriterionResult>? criteria = null, long? runId = null, ReviewStatus status = ReviewStatus.Fail)
        {
            var owner = runId ?? Run.Id;
            var start = Epoch.AddMinutes(++_clock);
            var execution = await Factory.Store.AddExecutionAsync(owner, $"review:{reviewer}#{round}", "review", "m");
            var row = await Factory.Store.AddReviewAsync(owner, new Review(1, execution.Id, status == ReviewStatus.Pass,
                "PRIVATE-SUMMARY", [], findings, Task: null, Criteria: criteria) { Reviewer = reviewer, Round = round, Status = status });
            Assert.Equal(ExecutionState.Running, Assert.Single(await Factory.Store.ListExecutionsAsync(owner), e => e.Id == execution.Id).State);
            await Factory.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
            await SqlAsync("UPDATE executions SET started_at=$start, finished_at=$end WHERE id=$id", ("$id", execution.Id),
                ("$start", start.ToString("O", CultureInfo.InvariantCulture)), ("$end", start.AddSeconds(10).ToString("O", CultureInfo.InvariantCulture)));
            await SqlAsync("UPDATE reviews SET created_at=$at WHERE id=$id", ("$id", row),
                ("$at", start.AddSeconds(9).ToString("O", CultureInfo.InvariantCulture)));
            return new(row, execution.Id);
        }
        public async Task<int> AssignmentAsync(int round, IReadOnlyList<string> refs, IReadOnlyList<string>? contexts = null)
        {
            var tasks = await Factory.Store.AddTasksAsync(Run.Id, 1,
                [new TaskDraft("PRIVATE-TASK", "PRIVATE-DESCRIPTION", [], [], FixRound: round)
                    { PanelAssignment = new(refs, contexts ?? []) }]);
            return Assert.Single(tasks).Number;
        }
        public async Task SqlAsync(string sql, params (string Key, object Value)[] values)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(Factory.Directory, "factory.db"), Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Parameters.AddWithValue("$run", Run.Id);
            foreach (var value in values) command.Parameters.AddWithValue(value.Key, value.Value);
            await command.ExecuteNonQueryAsync();
        }
        public ValueTask DisposeAsync() => Factory.DisposeAsync();
    }
}
