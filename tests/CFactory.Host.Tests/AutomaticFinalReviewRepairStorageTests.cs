using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class AutomaticFinalReviewRepairStorageTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cf-auto-repair-" + Guid.NewGuid().ToString("N"));
    private string Database => Path.Combine(_directory, "runs.db");
    private SqliteRunStore OpenStore() => new(Database, TimeProvider.System);
    private static readonly TaskDraft Repair = new("Automatic repair (round 2)", "Reviewer feedback and criterion details",
        ["AC1"], ["src"], FixRound: 999); // The durable originating round, not caller input, controls FixRound.

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static Task<bool> AllocateAsync(SqliteRunStore store, long id, int round = 2, int max = 5) =>
        store.TryAllocateAutomaticFinalReviewRepairAsync(id, round, max, ["42:0", "42:c:AC1"], [Repair],
            $"Automatic final-review repair from round {round}");

    private static async Task<long> SeedAsync(SqliteRunStore store)
    {
        await store.InitializeAsync();
        var run = await store.AddRunAsync("text", "original", PbiSnapshot.Create("saved PBI"),
            repo: "repo", repoPath: "repository", agentBackend: AgentBackends.ClaudeCode,
            hostingProvider: GitHosting.GitHub, githubRepository: "acme/widgets");
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.AddTasksAsync(run.Id, 3, [new TaskDraft("original", "Misleading references: 42:0 and 42:criterion:AC2", ["AC1"], ["old.cs"], FixRound: 1)]);
        await store.SetTaskDoneAsync(run.Id, 1, "commit", ["old.cs"], 10, 2);
        await store.SetTaskExplanationAsync(run.Id, 1, "saved explanation");
        await store.AddReviewAsync(run.Id, new Review(1, 100, false, "original feedback", [],
            [new ReviewFinding(RuleSeverity.Must, null, "old.cs", 7, "original problem", "suggestion")])
            { Reviewer = "code-quality", Round = 1, Status = ReviewStatus.Fail, Model = "sonnet" });
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack,
            ["1:0"], ["1:1"], "manual note"));
        await store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("build", true, 0, TimeSpan.FromSeconds(2))]);
        await store.AddInterventionAsync(run.Id, "fix", "human decision");
        return run.Id;
    }

    private static async Task<string> ExistingEvidenceAsync(SqliteRunStore store, long id) => JsonSerializer.Serialize(new
    {
        Run = await store.GetRunAsync(id),
        Reviews = await store.ListReviewsAsync(id),
        Verification = await store.ListVerifyResultsAsync(id),
        Tasks = (await store.ListTasksAsync(id)).Take(1).ToArray(),
        Decisions = (await store.ListReviewDecisionsAsync(id)).Take(1).ToArray(),
        Interventions = await store.ListInterventionsAsync(id)
    });

    // Capture the columns actually present in the historical layout, so later additive columns
    // do not hide changes to the original raw values (including serialized JSON text).
    private async Task<Dictionary<string, string[]>> HistoricalColumnsAsync()
    {
        var result = new Dictionary<string, string[]>();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
        await connection.OpenAsync();
        foreach (var table in new[] { "tasks", "reviews", "review_decisions" })
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"PRAGMA table_info({table})";
            await using var reader = await command.ExecuteReaderAsync();
            var columns = new List<string>();
            while (await reader.ReadAsync()) columns.Add(reader.GetString(1));
            result.Add(table, columns.ToArray());
        }
        return result;
    }

    private async Task<string> HistoricalRowsAsync(long id, Dictionary<string, string[]> columns)
    {
        var rows = new Dictionary<string, object?[]>();
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
        await connection.OpenAsync();
        foreach (var (table, names) in columns)
        {
            await using var command = connection.CreateCommand();
            var key = table == "tasks" ? "number = 1" : "id = 1";
            command.CommandText = $"SELECT {string.Join(", ", names.Select(n => "\"" + n + "\""))} FROM {table} WHERE run_id = $run AND {key}";
            command.Parameters.AddWithValue("$run", id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(table, values);
            Assert.False(await reader.ReadAsync());
        }
        return JsonSerializer.Serialize(rows);
    }

    private async Task GuardHistoricalRowsAsync(long id)
    {
        foreach (var table in new[] { "tasks", "reviews", "review_decisions" })
        {
            foreach (var operation in new[] { "UPDATE", "DELETE", "INSERT" })
            {
                var prefix = operation == "INSERT" ? "NEW" : "OLD";
                var qualifiedKey = table == "tasks" ? $"{prefix}.number = 1" : $"{prefix}.id = 1";
                await ExecuteAsync($"CREATE TRIGGER guard_{table}_{operation} BEFORE {operation} ON {table} " +
                    $"WHEN {prefix}.run_id = {id} AND {qualifiedKey} BEGIN SELECT RAISE(ABORT, 'historical row rewrite'); END;");
            }
        }
    }

    private static readonly PanelRepairAssignment FindingAssignment = new(["42:0", "99:3"], []);
    private static readonly PanelRepairAssignment ContextAssignment = new([], ["99:criterion:AC2"]);
    private static TaskDraft[] AssignedRepairs() =>
    [
        Repair with { PanelAssignment = FindingAssignment },
        Repair with { PanelAssignment = ContextAssignment }
    ];

    private static async Task AssertAssignmentsAsync(SqliteRunStore store, long id, int first)
    {
        var findings = Assert.IsType<PanelRepairAssignment>(await store.GetPanelRepairAssignmentAsync(id, first));
        Assert.Equal(new[] { "42:0", "99:3" }, findings.Findings);
        Assert.Empty(findings.CriterionContext);
        var context = Assert.IsType<PanelRepairAssignment>(await store.GetPanelRepairAssignmentAsync(id, first + 1));
        Assert.Empty(context.Findings);
        Assert.Equal(new[] { "99:criterion:AC2" }, context.CriterionContext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Assigned_batch_failure_rolls_back_siblings_and_can_retry(bool automatic)
    {
        long id;
        string original;
        await using (var store = OpenStore())
        {
            id = await SeedAsync(store);
            original = await ExistingEvidenceAsync(store, id);
            await ExecuteAsync("CREATE TRIGGER reject_second_assignment BEFORE INSERT ON panel_repair_assignments WHEN NEW.task_number = 3 BEGIN SELECT RAISE(ABORT, 'injected'); END;");
            if (automatic)
                await Assert.ThrowsAsync<SqliteException>(() => store.TryAllocateAutomaticFinalReviewRepairAsync(id, 2, 5, ["42:0"], AssignedRepairs(), "note"));
            else
                await Assert.ThrowsAsync<SqliteException>(() => store.AddTasksAsync(id, 3, AssignedRepairs()));
        }
        await using var reopened = OpenStore();
        await reopened.InitializeAsync();
        Assert.Single(await reopened.ListTasksAsync(id));
        Assert.Single(await reopened.ListReviewDecisionsAsync(id));
        Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(id));
        Assert.Null(await reopened.GetPanelRepairAssignmentAsync(id, 2));
        Assert.Null(await reopened.GetPanelRepairAssignmentAsync(id, 3));
        Assert.Equal(original, await ExistingEvidenceAsync(reopened, id));
        await ExecuteAsync("DROP TRIGGER reject_second_assignment;");
        if (automatic)
            Assert.True(await reopened.TryAllocateAutomaticFinalReviewRepairAsync(id, 2, 5, ["42:0"], AssignedRepairs(), "note"));
        else
            await reopened.AddTasksAsync(id, 3, AssignedRepairs());
        Assert.Equal(3, (await reopened.ListTasksAsync(id)).Count);
        Assert.Equal(automatic ? 2 : 1, (await reopened.ListReviewDecisionsAsync(id)).Count);
        if (automatic)
        {
            var marker = Assert.IsType<AutomaticFinalReviewRepairAllocation>(await reopened.GetAutomaticFinalReviewRepairAsync(id));
            Assert.Equal((id, 2, 2), (marker.RunId, marker.Round, marker.TaskNumber));
            Assert.False(await reopened.TryAllocateAutomaticFinalReviewRepairAsync(id, 3, 5, ["42:0"], AssignedRepairs(), "retry"));
        }
        else
            Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(id));
        await AssertAssignmentsAsync(reopened, id, 2);
    }

    [Fact]
    public async Task Automatic_send_back_carries_only_existing_human_criterion_dismissals()
    {
        await using var store = OpenStore();
        var id = await SeedAsync(store);
        await store.AddReviewDecisionAsync(id, new ReviewDecision(2, ReviewAction.SendBack,
            ["42:0"], ["1:criterion:AC2", "1:1"], "human choice"));
        Assert.True(await AllocateAsync(store, id, round: 3));
        var decisions = await store.ListReviewDecisionsAsync(id);
        Assert.Equal(["1:criterion:AC2"], decisions.Last().Dismissed);
        Assert.Equal(["1:criterion:AC2", "1:1"], decisions[^2].Dismissed);
        Assert.Single(await store.ListInterventionsAsync(id));
    }

    [Fact]
    public async Task Migration_and_reopen_preserve_manual_records_and_complete_allocation()
    {
        long id;
        string original;
        string rawOriginal;
        Dictionary<string, string[]> historicalColumns;
        AutomaticFinalReviewRepairAllocation allocation;
        var manual = new TaskDraft("Manual fix", "Reference-like text: 42:0 and 99:criterion:AC2", ["AC1"], ["manual.cs"], FixRound: 1);
        await using (var store = OpenStore())
        {
            id = await SeedAsync(store);
            original = await ExistingEvidenceAsync(store, id);
            // Recreate a version-15 database containing legacy/manual records, then upgrade twice.
            await ExecuteAsync("ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; DROP TABLE legacy_review_round_evidence; DROP TABLE task_recovery_handoffs; DROP TABLE task_recovery_claims; DROP TABLE task_checkpoints; ALTER TABLE runs DROP COLUMN is_held; ALTER TABLE tasks DROP COLUMN evidence; DROP TABLE automatic_final_review_repairs; DROP TABLE panel_repair_assignments; PRAGMA user_version=15;");
            historicalColumns = await HistoricalColumnsAsync();
            rawOriginal = await HistoricalRowsAsync(id, historicalColumns);
            await GuardHistoricalRowsAsync(id);
            await store.InitializeAsync();
            await store.InitializeAsync();
            Assert.Equal(rawOriginal, await HistoricalRowsAsync(id, historicalColumns));
            Assert.Equal(original, await ExistingEvidenceAsync(store, id));
            Assert.Null(await store.GetAutomaticFinalReviewRepairAsync(id));
            Assert.Null(await store.GetPanelRepairAssignmentAsync(id, 1));
            Assert.True(await store.TryAllocateAutomaticFinalReviewRepairAsync(id, 2, 5,
                ["42:0", "99:3", "99:criterion:AC2"], AssignedRepairs(), "Automatic"));
            await store.AddTasksAsync(id, 3, [.. AssignedRepairs(), manual]);
            Assert.Equal(rawOriginal, await HistoricalRowsAsync(id, historicalColumns));
            allocation = Assert.IsType<AutomaticFinalReviewRepairAllocation>(await store.GetAutomaticFinalReviewRepairAsync(id));
            Assert.Equal((id, 2, 2), (allocation.RunId, allocation.Round, allocation.TaskNumber));
            Assert.True(allocation.DecisionId > 0);
            Assert.NotEqual(default, allocation.CreatedAt);
        }
        await using (var reopened = OpenStore())
        {
            await reopened.InitializeAsync();
            Assert.Equal(allocation, await reopened.GetAutomaticFinalReviewRepairAsync(id));
            Assert.Equal(rawOriginal, await HistoricalRowsAsync(id, historicalColumns));
            Assert.Equal(original, await ExistingEvidenceAsync(reopened, id));
            Assert.False(await AllocateAsync(reopened, id));
            Assert.False(await AllocateAsync(reopened, id, round: 3));
            var task = (await reopened.ListTasksAsync(id))[1];
            Assert.Equal((2, 3, TaskState.Pending, (int?)2), (task.Number, task.Plan, task.State, task.FixRound));
            Assert.Equal(Repair.Title, task.Title);
            Assert.Equal(Repair.Description, task.Description);
            Assert.Equal(Repair.Criteria, task.Criteria);
            Assert.Equal(Repair.Areas, task.Areas);
            var decision = (await reopened.ListReviewDecisionsAsync(id))[1];
            Assert.Equal(ReviewAction.SendBack, decision.Action);
            Assert.Equal(2, decision.Round);
            Assert.Equal(new[] { "42:0", "99:3", "99:criterion:AC2" }, decision.Selected);
            Assert.Empty(decision.Dismissed);
            Assert.Contains("Automatic", decision.Note);
            var tasks = await reopened.ListTasksAsync(id);
            Assert.Equal(6, tasks.Count);
            Assert.Equal((6, manual.Title, manual.Description), (tasks[5].Number, tasks[5].Title, tasks[5].Description));
            Assert.Null(await reopened.GetPanelRepairAssignmentAsync(id, 1));
            Assert.Null(await reopened.GetPanelRepairAssignmentAsync(id, 6));
            await AssertAssignmentsAsync(reopened, id, 2);
            await AssertAssignmentsAsync(reopened, id, 4);
            Assert.Equal(2, (await reopened.ListReviewDecisionsAsync(id)).Count);
            Assert.Single(await reopened.ListInterventionsAsync(id));
        }
    }

    [Theory]
    [InlineData("tasks")]
    [InlineData("automatic_final_review_repairs")]
    public async Task Failure_between_writes_rolls_back_everything_even_after_reopen(string failingTable)
    {
        long id;
        string original;
        await using (var store = OpenStore())
        {
            id = await SeedAsync(store);
            original = await ExistingEvidenceAsync(store, id);
            await ExecuteAsync($"CREATE TRIGGER reject_repair BEFORE INSERT ON {failingTable} BEGIN SELECT RAISE(ABORT, 'injected failure'); END;");
            await Assert.ThrowsAsync<SqliteException>(() => AllocateAsync(store, id));
        }
        await using (var reopened = OpenStore())
        {
            await reopened.InitializeAsync();
            Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(id));
            Assert.Equal(original, await ExistingEvidenceAsync(reopened, id));
            Assert.Single(await reopened.ListTasksAsync(id));
            Assert.Single(await reopened.ListReviewDecisionsAsync(id));
            await ExecuteAsync("DROP TRIGGER reject_repair;");
            Assert.True(await AllocateAsync(reopened, id));
            Assert.Equal(2, (await reopened.ListTasksAsync(id)).Count);
            Assert.Equal(2, (await reopened.ListReviewDecisionsAsync(id)).Count);
        }
    }

    [Fact]
    public async Task Concurrent_store_instances_allocate_only_one_complete_set()
    {
        long id;
        string original, reviews, decisions, interventions;
        bool[] results;
        var selections = new[] { new[] { "42:0", "42:criterion:AC1" }, new[] { "99:3", "99:criterion:AC2" } };
        var batches = new[]
        {
            new[]
            {
                Repair with { Title = "first finding", PanelAssignment = new(["42:0"], ["42:criterion:AC1"]) },
                Repair with { Title = "first context", PanelAssignment = new([], ["42:criterion:AC1"]) }
            },
            new[]
            {
                Repair with { Title = "second finding", PanelAssignment = new(["99:3"], ["99:criterion:AC2"]) },
                Repair with { Title = "second context", PanelAssignment = new([], ["99:criterion:AC2"]) }
            }
        };
        await using (var first = OpenStore())
        await using (var second = OpenStore())
        {
            id = await SeedAsync(first);
            await first.AddReviewDecisionAsync(id, new ReviewDecision(2, ReviewAction.SendBack,
                ["42:1"], ["1:criterion:AC2", "1:1"], "prior human choice"));
            original = await ExistingEvidenceAsync(first, id);
            reviews = JsonSerializer.Serialize(await first.ListReviewsAsync(id));
            decisions = JsonSerializer.Serialize(await first.ListReviewDecisionsAsync(id));
            interventions = JsonSerializer.Serialize(await first.ListInterventionsAsync(id));
            await second.InitializeAsync();
            results = await Task.WhenAll(
                Task.Run(() => first.TryAllocateAutomaticFinalReviewRepairAsync(id, 3, 5, selections[0], batches[0], "first automatic")),
                Task.Run(() => second.TryAllocateAutomaticFinalReviewRepairAsync(id, 3, 5, selections[1], batches[1], "second automatic")));
            Assert.Single(results, x => x);
            Assert.Single(results, x => !x);
        }

        var winner = results[0] ? 0 : 1;
        await using var reopened = OpenStore();
        await reopened.InitializeAsync();
        Assert.Equal(original, await ExistingEvidenceAsync(reopened, id));
        Assert.Equal(reviews, JsonSerializer.Serialize(await reopened.ListReviewsAsync(id)));
        Assert.Equal(interventions, JsonSerializer.Serialize(await reopened.ListInterventionsAsync(id)));
        var savedDecisions = await reopened.ListReviewDecisionsAsync(id);
        Assert.Equal(3, savedDecisions.Count);
        Assert.Equal(decisions, JsonSerializer.Serialize(savedDecisions.Take(2).ToArray()));
        var decision = savedDecisions[2];
        Assert.Equal((3, ReviewAction.SendBack), (decision.Round, decision.Action));
        Assert.Equal(selections[winner], decision.Selected);
        Assert.Equal(new[] { "1:criterion:AC2" }, decision.Dismissed);
        Assert.Equal(winner == 0 ? "first automatic" : "second automatic", decision.Note);
        Assert.Null(decision.CarryDismissalsIntoPendingRound);
        var marker = Assert.IsType<AutomaticFinalReviewRepairAllocation>(await reopened.GetAutomaticFinalReviewRepairAsync(id));
        Assert.Equal((id, 3, 2), (marker.RunId, marker.Round, marker.TaskNumber));
        Assert.True(marker.DecisionId > 0);
        var tasks = await reopened.ListTasksAsync(id);
        Assert.Equal(3, tasks.Count);
        Assert.Null(await reopened.GetPanelRepairAssignmentAsync(id, 1));
        for (var i = 0; i < 2; i++)
        {
            var draft = batches[winner][i];
            var task = tasks[i + 1];
            Assert.Equal((i + 2, draft.Title, draft.Description, TaskState.Pending, (int?)3),
                (task.Number, task.Title, task.Description, task.State, task.FixRound));
            Assert.Equal(draft.Criteria, task.Criteria);
            Assert.Equal(draft.Areas, task.Areas);
            var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(id, task.Number));
            Assert.Equal(draft.PanelAssignment!.Findings, assignment.Findings);
            Assert.Equal(draft.PanelAssignment.CriterionContext, assignment.CriterionContext);
        }
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM panel_repair_assignments WHERE run_id = $run";
        command.Parameters.AddWithValue("$run", id);
        Assert.Equal(2L, (long)(await command.ExecuteScalarAsync())!);
        command.CommandText = "SELECT COUNT(*) FROM review_decisions WHERE run_id = $run AND id = $decision AND note = $note";
        command.Parameters.AddWithValue("$decision", marker.DecisionId);
        command.Parameters.AddWithValue("$note", decision.Note!);
        Assert.Equal(1L, (long)(await command.ExecuteScalarAsync())!);
        Assert.False(await reopened.TryAllocateAutomaticFinalReviewRepairAsync(id, 4, 5, selections[1 - winner], batches[1 - winner], "retry"));
    }

    [Theory]
    [InlineData(1, 5)] // stale round
    [InlineData(3, 5)] // future round
    [InlineData(2, 2)] // no remaining panel round
    [InlineData(2, 1)]
    public async Task Ineligible_round_does_not_change_any_saved_value(int round, int max)
    {
        long id;
        string original;
        await using (var store = OpenStore())
        {
            id = await SeedAsync(store);
            original = await ExistingEvidenceAsync(store, id);
            Assert.False(await store.TryAllocateAutomaticFinalReviewRepairAsync(id, round, max,
                ["42:0", "99:criterion:AC2"], AssignedRepairs(), "refused automatic"));
        }
        await using var reopened = OpenStore();
        await reopened.InitializeAsync();
        Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(id));
        Assert.Equal(original, await ExistingEvidenceAsync(reopened, id));
        Assert.Single(await reopened.ListReviewDecisionsAsync(id));
        Assert.Single(await reopened.ListTasksAsync(id));
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM panel_repair_assignments WHERE run_id = $run";
        command.Parameters.AddWithValue("$run", id);
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Nonrunning_or_missing_run_cannot_allocate_and_empty_run_uses_first_number_and_plan()
    {
        await using var store = OpenStore();
        await store.InitializeAsync();
        var run = await store.AddRunAsync("text", "empty", PbiSnapshot.Create("text"));
        Assert.False(await AllocateAsync(store, run.Id, round: 1));
        Assert.False(await AllocateAsync(store, long.MaxValue, round: 1));
        Assert.Empty(await store.ListReviewDecisionsAsync(run.Id));
        Assert.Empty(await store.ListTasksAsync(run.Id));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        Assert.True(await AllocateAsync(store, run.Id, round: 1));
        var task = Assert.Single(await store.ListTasksAsync(run.Id));
        Assert.Equal((1, 1, (int?)1), (task.Number, task.Plan, task.FixRound));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
