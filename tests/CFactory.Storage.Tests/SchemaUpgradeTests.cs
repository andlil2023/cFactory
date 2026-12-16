using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Storage.Tests;

public sealed class SchemaUpgradeTests : IDisposable
{
    internal const string DropRouting = "ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; DROP TABLE legacy_review_round_evidence; ";
    private const string DropV18 = DropRouting + "DROP TABLE task_recovery_handoffs; DROP TABLE task_recovery_claims; DROP TABLE task_checkpoints; ALTER TABLE runs DROP COLUMN is_held; ";
    private const string DropV17 = DropV18 + "ALTER TABLE tasks DROP COLUMN evidence; ";
    private const string DropV16 = DropV17 + """
        DROP TABLE automatic_final_review_repairs;

        """;

    private const string DropV15 = DropV16 + """
        DROP TABLE pr_outcomes;

        """;

    private const string DropV14 = DropV15 + """
        ALTER TABLE runs DROP COLUMN github_repository;
        ALTER TABLE runs DROP COLUMN hosting_provider;

        """;

    private const string DropV13 = DropV14 + """
        ALTER TABLE executions DROP COLUMN provider;
        ALTER TABLE executions DROP COLUMN agent_backend;
        ALTER TABLE runs DROP COLUMN agent_backend;

        """;

    internal const string DropV12 = DropV13 + """
        DROP TABLE run_unblocks;
        ALTER TABLE tasks DROP COLUMN blocked_on;
        ALTER TABLE tasks DROP COLUMN blocked_reason;

        """;

    // Undoes the version-12 and the version-11 upgrade.
    internal const string DropV11 = DropV12 + """
        DROP TABLE bench_items;
        DROP TABLE bench_runs;
        ALTER TABLE runs DROP COLUMN base_commit;
        ALTER TABLE runs DROP COLUMN bench_id;

        """;

    // Undoes the version-12, version-11 and version-10 upgrades.
    internal const string DropV10 = DropV11 + """
        DROP TABLE interventions;
        DROP TABLE run_pauses;
        ALTER TABLE executions DROP COLUMN cache_creation_tokens;
        ALTER TABLE executions DROP COLUMN cache_read_tokens;
        ALTER TABLE executions DROP COLUMN cost_usd;
        ALTER TABLE executions DROP COLUMN turns;
        ALTER TABLE executions DROP COLUMN api_duration_ms;
        ALTER TABLE tasks DROP COLUMN lines_added;
        ALTER TABLE tasks DROP COLUMN lines_removed;
        ALTER TABLE runs DROP COLUMN metrics_recorded;

        """;

    // Undoes the version-10 and the version-9 upgrade.
    internal const string DropV9 = DropV10 + """
        DROP TABLE review_decisions;
        ALTER TABLE reviews DROP COLUMN reviewer;
        ALTER TABLE reviews DROP COLUMN round;
        ALTER TABLE reviews DROP COLUMN model;
        ALTER TABLE reviews DROP COLUMN status;
        ALTER TABLE tasks DROP COLUMN fix_round;
        ALTER TABLE tasks DROP COLUMN explanation;

        """;

    // The slice-1 DDL, verbatim.
    private const string Slice1Ddl = """
        CREATE TABLE IF NOT EXISTS runs (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            source          TEXT NOT NULL,
            title           TEXT NOT NULL,
            snapshot_text   TEXT NOT NULL,
            snapshot_sha256 TEXT NOT NULL,
            state           TEXT NOT NULL,
            failure_reason  TEXT NULL,
            created_at      TEXT NOT NULL,
            started_at      TEXT NULL,
            finished_at     TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS executions (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id        INTEGER NOT NULL REFERENCES runs(id),
            stage         TEXT NOT NULL,
            role          TEXT NOT NULL,
            model         TEXT NOT NULL,
            state         TEXT NOT NULL,
            started_at    TEXT NOT NULL,
            finished_at   TEXT NULL,
            input_tokens  INTEGER NOT NULL DEFAULT 0,
            output_tokens INTEGER NOT NULL DEFAULT 0,
            error         TEXT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_executions_run ON executions(run_id);

        CREATE TABLE IF NOT EXISTS output_events (
            execution_id INTEGER NOT NULL REFERENCES executions(id),
            seq          INTEGER NOT NULL,
            at           TEXT NOT NULL,
            kind         TEXT NOT NULL,
            text         TEXT NOT NULL,
            PRIMARY KEY (execution_id, seq)
        );
        """;

    // The version-1 upgrade, verbatim.
    private const string V1Upgrade = """
        ALTER TABLE runs ADD COLUMN repo TEXT NULL;
        ALTER TABLE runs ADD COLUMN repo_path TEXT NULL;
        ALTER TABLE runs ADD COLUMN branch TEXT NULL;
        ALTER TABLE runs ADD COLUMN worktree_path TEXT NULL;
        ALTER TABLE runs ADD COLUMN commit_sha TEXT NULL;
        ALTER TABLE runs ADD COLUMN changed_files TEXT NULL;
        ALTER TABLE executions ADD COLUMN attempt INTEGER NOT NULL DEFAULT 1;

        CREATE TABLE attempt_feedback (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id     INTEGER NOT NULL REFERENCES runs(id),
            step       TEXT NOT NULL,
            attempt    INTEGER NOT NULL,
            json       TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_attempt_feedback_run ON attempt_feedback(run_id);
        """;

    // The version-2 upgrade, verbatim.
    private const string V2Upgrade = """

        CREATE TABLE reviews (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            run_id       INTEGER NOT NULL REFERENCES runs(id),
            attempt      INTEGER NOT NULL,
            execution_id INTEGER NOT NULL,
            approved     INTEGER NOT NULL,
            summary      TEXT NOT NULL,
            rules        TEXT NOT NULL,
            findings     TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        CREATE INDEX ix_reviews_run ON reviews(run_id);
        """;

    // The version-3 upgrade, verbatim.
    private const string V3Upgrade = """

        ALTER TABLE runs ADD COLUMN proceeds_from INTEGER NULL;

        CREATE TABLE specifications (
            run_id       INTEGER PRIMARY KEY REFERENCES runs(id),
            execution_id INTEGER NOT NULL,
            outcome      TEXT NOT NULL,
            summary      TEXT NOT NULL,
            criteria     TEXT NOT NULL,
            gaps         TEXT NOT NULL,
            areas        TEXT NOT NULL,
            created_at   TEXT NOT NULL
        );
        """;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-upgrade-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private readonly List<SqliteRunStore> _stores = [];

    private string DbPath => Path.Combine(_dir, "factory.db");

    public void Dispose()
    {
        foreach (var s in _stores) s.DisposeAsync().AsTask().GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private SqliteConnection RawConnection() =>
        new(new SqliteConnectionStringBuilder { DataSource = DbPath }.ToString());

    private async Task CreateSlice1DatabaseAsync()
    {
        Directory.CreateDirectory(_dir);
        await using var conn = RawConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = Slice1Ddl + """

            INSERT INTO runs (source, title, snapshot_text, snapshot_sha256, state, created_at)
            VALUES ('text', 'Old run', 'body', 'abc', 'Succeeded', '2026-01-01T00:00:00.0000000+00:00');
            INSERT INTO executions (run_id, stage, role, model, state, started_at)
            VALUES (1, 'summarise', 'summariser', 'haiku', 'Succeeded', '2026-01-01T00:00:00.0000000+00:00');
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<SqliteRunStore> OpenAsync()
    {
        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await store.InitializeAsync();
        return store;
    }

    [Fact]
    public async Task Version_13_runs_keep_Azure_defaults_and_can_store_a_GitHub_destination_after_upgrade()
    {
        var first = await OpenAsync();
        var legacy = await first.AddRunAsync("pbi:23", "Azure", PbiSnapshot.Create("legacy"), agentBackend: AgentBackends.Pi);
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV14 + "PRAGMA user_version = 13;";
            await cmd.ExecuteNonQueryAsync();
        }
        var store = await OpenAsync();
        var old = (await store.GetRunAsync(legacy.Id))!;
        Assert.Equal(AgentBackends.Pi, old.AgentBackend);
        Assert.Equal(GitHosting.AzureDevOps, old.HostingProvider);
        Assert.Null(old.GitHubRepository);

        var added = await store.AddRunAsync("https://github.com/acme/widgets/issues/23", "GitHub", PbiSnapshot.Create("body"),
            hostingProvider: GitHosting.GitHub, githubRepository: "acme/widgets");
        Assert.Equal(added, await store.GetRunAsync(added.Id));
        Assert.Equal("acme/widgets", added.GitHubRepository);
        Assert.Equal(32, await UserVersionAsync());
    }

    [Fact]
    public async Task Pass_history_survives_reopen_and_is_scoped_to_run_and_task()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("source", "title", PbiSnapshot.Create("body"));
        var other = await store.AddRunAsync("source", "other", PbiSnapshot.Create("body"));
        await store.SetPassHistoryAsync(run.Id, 1, "bounded handoff");
        var reopened = await OpenAsync();
        Assert.Equal("bounded handoff", await reopened.GetPassHistoryAsync(run.Id, 1));
        Assert.Null(await reopened.GetPassHistoryAsync(run.Id, 2));
        Assert.Null(await reopened.GetPassHistoryAsync(other.Id, 1));
        await reopened.SetPassHistoryAsync(run.Id, 1, null);
        Assert.Null(await store.GetPassHistoryAsync(run.Id, 1));
    }

    [Fact]
    public async Task Upgrading_v28_does_not_invent_limits_for_legacy_decisions()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Historical limits", PbiSnapshot.Create("body"));
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE replans DROP COLUMN limits_json;
                INSERT INTO replans (run_id, plan, failed_task, execution_id, solvable, reason, met, created_at)
                VALUES ($run, 2, 1, 42, 1, 'Original split', '["AC1"]', '2026-01-01T00:00:00.0000000+00:00');
                PRAGMA user_version = 28;
                """;
            cmd.Parameters.AddWithValue("$run", run.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        var upgraded = await OpenAsync();
        await upgraded.AddReplanAsync(run.Id, new Replan(3, 2, 43, false, "Cannot split", [], Limits: new(0, 7)));
        var reopened = await OpenAsync();
        var decisions = await reopened.ListReplansAsync(run.Id);
        Assert.Collection(decisions,
            legacy =>
            {
                Assert.Null(legacy.Limits);
                Assert.Equal("Original split", legacy.Reason);
                Assert.Equal(["AC1"], legacy.Met);
            },
            current => Assert.Equal(new ReplanLimits(0, 7), current.Limits));
    }

    private async Task<long> UserVersionAsync()
    {
        await using var conn = RawConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    [Fact]
    public async Task A_slice1_database_is_upgraded_and_old_runs_stay_readable()
    {
        await CreateSlice1DatabaseAsync();
        var store = await OpenAsync();

        var run = await store.GetRunAsync(1);
        Assert.NotNull(run);
        Assert.Equal("Old run", run.Title);
        Assert.Null(run.Repo);
        Assert.Null(run.ChangedFiles);
        Assert.Equal(1, (await store.ListExecutionsAsync(1))[0].Attempt);
        await store.AddFeedbackAsync(1, "implement", AttemptFeedback.Create(1, "agent", "r", "s", "d", []));
        Assert.Single(await store.ListFeedbackAsync(1));
    }

    [Fact]
    public async Task Opening_an_upgraded_database_again_changes_nothing()
    {
        await CreateSlice1DatabaseAsync();
        await OpenAsync();
        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Single(await store.ListRunsAsync());
    }

    [Fact]
    public async Task A_version_1_database_gains_the_reviews_table_and_keeps_its_runs()
    {
        await CreateSlice1DatabaseAsync();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = V1Upgrade + """

                INSERT INTO attempt_feedback (run_id, step, attempt, json, created_at)
                VALUES (1, 'implement', 1, '{"attempt":1,"source":"agent","reason":"r","summary":"s","details":"d","changedFiles":[]}', '2026-01-01T00:00:00.0000000+00:00');
                PRAGMA user_version = 1;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(1, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal("Old run", (await store.GetRunAsync(1))!.Title);
        var feedback = Assert.Single(await store.ListFeedbackAsync(1));
        Assert.Equal("implement", feedback.Step);
        Assert.Equal("d", feedback.Feedback.Details);
        Assert.Empty(await store.ListReviewsAsync(1));
        await store.AddReviewAsync(1, new Review(1, 1, true, "ok", [], []));
        Assert.Single(await store.ListReviewsAsync(1));
    }

    [Fact]
    public async Task A_slice_1_database_upgrades_straight_to_version_4()
    {
        await CreateSlice1DatabaseAsync();
        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Empty(await store.ListReviewsAsync(1));
        await store.AddReviewAsync(1, new Review(1, 1, false, "no", ["r"],
            [new ReviewFinding(RuleSeverity.Must, "r", null, null, "p", null)]));
        Assert.Single(await store.ListReviewsAsync(1));
    }

    [Fact]
    public async Task A_version_2_database_is_upgraded_in_place()
    {
        await CreateSlice1DatabaseAsync();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = V1Upgrade + V2Upgrade + """

                INSERT INTO reviews (run_id, attempt, execution_id, approved, summary, rules, findings, created_at)
                VALUES (1, 1, 1, 1, 'fine', '[]', '[]', '2026-01-01T00:00:00.0000000+00:00');
                PRAGMA user_version = 2;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(2, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        var run = (await store.GetRunAsync(1))!;
        Assert.Equal("Old run", run.Title);
        Assert.Null(run.ProceedsFrom);
        Assert.Null(await store.GetSpecificationAsync(1));
        Assert.Equal("fine", Assert.Single(await store.ListReviewsAsync(1)).Summary);
    }

    [Fact]
    public async Task A_review_stored_before_evidence_existed_reads_back_with_empty_evidence()
    {
        await CreateSlice1DatabaseAsync();
        var store = await OpenAsync();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO reviews (run_id, attempt, execution_id, approved, summary, rules, findings, created_at, task, criteria)
                VALUES (1, 1, 1, 1, 'legacy', '[]', '[]', '2026-01-01T00:00:00.0000000+00:00', NULL,
                        '[{"id":"AC1","met":true,"reason":"r"}]');
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var review = Assert.Single(await store.ListReviewsAsync(1));
        var criterion = Assert.Single(review.Criteria);
        Assert.Equal("AC1", criterion.Id);
        Assert.True(criterion.Met);
        Assert.Empty(criterion.Evidence);
    }

    [Fact]
    public async Task A_version_3_database_is_upgraded_to_4_and_keeps_its_runs()
    {
        await CreateSlice1DatabaseAsync();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = V1Upgrade + V2Upgrade + V3Upgrade + """

                INSERT INTO attempt_feedback (run_id, step, attempt, json, created_at)
                VALUES (1, 'implement', 1, '{"attempt":1,"source":"agent","reason":"r","summary":"s","details":"d","changedFiles":[]}', '2026-01-01T00:00:00.0000000+00:00');
                INSERT INTO reviews (run_id, attempt, execution_id, approved, summary, rules, findings, created_at)
                VALUES (1, 1, 1, 1, 'fine', '[]', '[]', '2026-01-01T00:00:00.0000000+00:00');
                PRAGMA user_version = 3;
                """;
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(3, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal("Old run", (await store.GetRunAsync(1))!.Title);
        var execution = Assert.Single(await store.ListExecutionsAsync(1));
        Assert.Equal("summarise", execution.Stage);
        Assert.Null(execution.Task);
        var feedback = Assert.Single(await store.ListStoredFeedbackAsync(1));
        Assert.Equal("d", feedback.Feedback.Details);
        Assert.Null(feedback.Task);
        var review = Assert.Single(await store.ListReviewsAsync(1));
        Assert.Equal("fine", review.Summary);
        Assert.Null(review.Task);
        Assert.Empty(review.Criteria);
        Assert.Empty(await store.ListTasksAsync(1));
        Assert.Empty(await store.ListReplansAsync(1));
    }

    [Fact]
    public async Task A_failed_upgrade_rolls_back_and_leaves_the_database_at_version_0()
    {
        await CreateSlice1DatabaseAsync();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE runs ADD COLUMN repo TEXT NULL"; // makes the upgrade's first ALTER fail
            await cmd.ExecuteNonQueryAsync();
        }

        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await Assert.ThrowsAsync<SqliteException>(() => store.InitializeAsync());

        Assert.Equal(0, await UserVersionAsync());
        await using var check = RawConnection();
        await check.OpenAsync();
        await using var q = check.CreateCommand();
        q.CommandText = "SELECT COUNT(*) FROM runs";
        Assert.Equal(1L, (long)(await q.ExecuteScalarAsync())!);
        q.CommandText = "SELECT COUNT(*) FROM pragma_table_info('runs') WHERE name = 'branch'";
        Assert.Equal(0L, (long)(await q.ExecuteScalarAsync())!);
        q.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'attempt_feedback'";
        Assert.Equal(0L, (long)(await q.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Two_stores_upgrading_the_same_slice1_file_at_once_both_succeed()
    {
        await CreateSlice1DatabaseAsync();
        var a = new SqliteRunStore(DbPath, _time);
        var b = new SqliteRunStore(DbPath, _time);
        _stores.Add(a);
        _stores.Add(b);

        await Task.WhenAll(Task.Run(a.InitializeAsync), Task.Run(b.InitializeAsync));

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal("Old run", (await a.GetRunAsync(1))!.Title);
        Assert.Single(await b.ListRunsAsync());
    }

    [Fact]
    public async Task A_slice_1_database_gains_an_empty_verify_results_table()
    {
        await CreateSlice1DatabaseAsync();
        var store = await OpenAsync();

        Assert.Empty(await store.ListVerifyResultsAsync(1));
        await store.ReplaceVerifyResultsAsync(1, [new VerifyResult("build", true, 0, TimeSpan.FromSeconds(2))]);
        Assert.Single(await store.ListVerifyResultsAsync(1));
    }

    [Fact]
    public async Task A_version_6_database_upgrades_to_7_and_keeps_its_runs()
    {
        var first = await OpenAsync();
        await first.AddRunAsync("text", "Six", PbiSnapshot.Create("t"));
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV9 + "ALTER TABLE runs DROP COLUMN pr_id; ALTER TABLE runs DROP COLUMN pr_url; ALTER TABLE runs DROP COLUMN resume_at; PRAGMA user_version = 6;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(6, await UserVersionAsync());

        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await store.InitializeAsync();

        Assert.Equal(32, await UserVersionAsync());
        var run = Assert.Single(await store.ListRunsAsync());
        Assert.Equal("Six", run.Title);
        Assert.Null(run.PullRequestId);
        Assert.Null(run.PullRequestUrl);
    }

    [Fact]
    public async Task A_version_7_database_upgrades_to_8_and_keeps_its_runs()
    {
        var first = await OpenAsync();
        var added = await first.AddRunAsync("text", "Seven", PbiSnapshot.Create("t"));
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV9 + "ALTER TABLE runs DROP COLUMN resume_at; PRAGMA user_version = 7;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(7,await UserVersionAsync());

        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await store.InitializeAsync();

        Assert.Equal(32, await UserVersionAsync());
        var run = Assert.Single(await store.ListRunsAsync());
        Assert.Equal("Seven", run.Title);
        Assert.Null(run.ResumeAt);

        await store.SetRunStateAsync(added.Id, RunState.Running);
        var resumeAt = new DateTimeOffset(2025, 11, 26, 12, 1, 0, TimeSpan.Zero);
        var paused = await store.PauseRunAsync(added.Id, resumeAt);
        Assert.Equal(RunState.Paused, paused.State);
        Assert.Equal(resumeAt, (await store.GetRunAsync(added.Id))!.ResumeAt);
    }

    [Fact]
    public async Task A_fresh_database_is_at_version_28()
    {
        await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
    }

    [Fact]
    public async Task A_version_9_database_upgrades_to_10_keeps_its_rows_reads_unknowns_and_derives_interventions()
    {
        var first = await OpenAsync();
        var origin = await first.AddRunAsync("text", "Origin", PbiSnapshot.Create("t"), "repo", "/r");
        var proceeded = await first.AddRunAsync("text", "Proceeded", PbiSnapshot.Create("t"), "repo", "/r", origin.Id);
        var exec = await first.AddExecutionAsync(origin.Id, "implement", "implement", "m");
        await first.FinishExecutionAsync(exec.Id, ExecutionState.Succeeded, 10, 20, null,
            new ExecutionUsage(1, 2, 0.5m, 3, 400));
        await first.AddReviewDecisionAsync(origin.Id, new ReviewDecision(1, ReviewAction.SendBack, [], [], null, _time.GetUtcNow()));
        await first.AddReviewDecisionAsync(origin.Id, new ReviewDecision(2, ReviewAction.Accept, [], [], null, _time.GetUtcNow()));
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV10 + "PRAGMA user_version = 9;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(9L, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal(2, (await store.ListRunsAsync()).Count);
        Assert.All(await store.ListRunsAsync(), r => Assert.False(r.MetricsRecorded));
        var execution = Assert.Single(await store.ListExecutionsAsync(origin.Id));
        Assert.Equal(10, execution.InputTokens);
        Assert.Null(execution.CacheCreationTokens);
        Assert.Null(execution.CacheReadTokens);
        Assert.Null(execution.CostUsd);
        Assert.Null(execution.Turns);
        Assert.Null(execution.ApiDurationMs);
        Assert.Equal(2, (await store.ListReviewDecisionsAsync(origin.Id)).Count);

        await using var check = RawConnection();
        await check.OpenAsync();
        await using var q = check.CreateCommand();
        q.CommandText = "SELECT run_id, kind FROM interventions ORDER BY kind, run_id";
        var rows = new List<(long, string)>();
        await using (var r = await q.ExecuteReaderAsync())
            while (await r.ReadAsync()) rows.Add((r.GetInt64(0), r.GetString(1)));
        Assert.Equal(
            [(origin.Id, "accept"), (origin.Id, "fix"), (origin.Id, "proceed"), (proceeded.Id, "proceed")],
            rows);
    }

    [Fact]
    public async Task A_version_10_database_upgrades_with_runs_intact_and_new_columns_null()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Old", PbiSnapshot.Create("t"), "repo", "/r");
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV11 + "PRAGMA user_version = 10;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(10L, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        var read = Assert.Single(await store.ListRunsAsync());
        Assert.Equal(run.Id, read.Id);
        Assert.Equal("Old", read.Title);
        Assert.Null(read.BaseCommit);
        Assert.Null(read.BenchId);
        Assert.Empty(await ((IBenchStore)store).ListBenchesAsync());
    }

    [Fact]
    public async Task Execution_usage_round_trips_and_missing_usage_stays_null()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("t"));
        Assert.True(run.MetricsRecorded);
        var a = await store.AddExecutionAsync(run.Id, "s", "implement", "m");
        var b = await store.AddExecutionAsync(run.Id, "s", "implement", "m");

        var full = await store.FinishExecutionAsync(a.Id, ExecutionState.Succeeded, 1, 2, null,
            new ExecutionUsage(3, 4, 0.25m, 5, 6000));
        var none = await store.FinishExecutionAsync(b.Id, ExecutionState.Succeeded, 1, 2, null);

        Assert.Equal((3, 4, 0.25m, 5, 6000L), (full.CacheCreationTokens, full.CacheReadTokens, full.CostUsd, full.Turns, full.ApiDurationMs));
        Assert.Null(none.CacheCreationTokens);
        Assert.Null(none.CostUsd);
        Assert.Null(none.Turns);
    }

    [Fact]
    public async Task A_version_11_database_upgrades_to_12_and_its_tasks_read_back_unblocked()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Eleven", PbiSnapshot.Create("t"));
        await first.AddTasksAsync(run.Id, 1, [new TaskDraft("Old task", "Do it.", ["AC1"], ["src"])]);
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV12 + "PRAGMA user_version = 11;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(11L, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal("Eleven", (await store.GetRunAsync(run.Id))!.Title);
        var task = Assert.Single(await store.ListTasksAsync(run.Id));
        Assert.Equal("Old task", task.Title);
        Assert.Equal(TaskState.Pending, task.State);
        Assert.Null(task.BlockedOn);
        Assert.Null(task.BlockedReason);

        var added = await store.AddTasksAsync(run.Id, 1, [new TaskDraft("New", "", [], [], BlockedOn: "serverAPI", BlockedReason: "Not published.")]);
        Assert.Equal(TaskState.Blocked, Assert.Single(added).State);
    }

    [Fact]
    public async Task A_version_14_database_upgrades_to_15_with_pr_outcomes_and_keeps_its_runs()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Fourteen", PbiSnapshot.Create("t"));
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV15 + "PRAGMA user_version = 14;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(14L, await UserVersionAsync());

        var store = await OpenAsync();

        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal("Fourteen", (await store.GetRunAsync(run.Id))!.Title);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));
        await using var check = RawConnection();
        await check.OpenAsync();
        await using var info = check.CreateCommand();
        info.CommandText = "SELECT name FROM pragma_table_info('pr_outcomes') ORDER BY cid";
        var columns = new List<string>();
        await using (var r = await info.ExecuteReaderAsync())
            while (await r.ReadAsync()) columns.Add(r.GetString(0));
        Assert.Equal(["run_id", "status", "created_at", "closed_at", "merged_as_is", "human_commits", "human_lines_added",
            "human_lines_removed", "revert_pr_id", "final", "synced_at"], columns);
    }

    [Fact]
    public async Task Version_15_upgrades_to_16_preserving_pr_outcomes()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Fifteen", PbiSnapshot.Create("t"));
        var now = new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
        var outcome = new PrOutcome(run.Id, "active", now, null, null, null, null, null, null, false, now);
        await first.UpsertPrOutcomeAsync(outcome);
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV16 + "PRAGMA user_version = 15;";
            await cmd.ExecuteNonQueryAsync();
        }

        var store = await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal(outcome, await store.GetPrOutcomeAsync(run.Id));
        await using var check = RawConnection();
        await check.OpenAsync();
        await using var cmd2 = check.CreateCommand();
        cmd2.CommandText = "SELECT count(*) FROM automatic_final_review_repairs";
        Assert.Equal(0L, (long)(await cmd2.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Evidence_survives_initial_and_replacement_plans_after_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "Evidence", PbiSnapshot.Create("t"));
        var first = new TaskEvidence("AC1", "merged before original", "excluded");
        var second = new TaskEvidence("AC2", "merged exactly 30 days later", "included") { FixtureFiles = ["tests/RetentionTests.cs"] };
        await store.AddTasksAsync(run.Id, 1, [new TaskDraft("First", "Original description", ["AC1"], ["src"], Evidence: first)]);
        await store.ReplacePendingTasksAsync(run.Id, 2, [new TaskDraft("Second", "Replacement description", ["AC2"], ["docs"], Evidence: second)]);

        var reopened = await OpenAsync();
        var tasks = await reopened.ListTasksAsync(run.Id);
        Assert.Equal(2, tasks.Count);
        Assert.Equal(TaskState.Replaced, tasks[0].State);
        Assert.Equal("Original description", tasks[0].Description);
        Assert.Equal(first, tasks[0].Evidence);
        Assert.Equal("Replacement description", tasks[1].Description);
        var saved = Assert.IsType<TaskEvidence>(tasks[1].Evidence);
        Assert.Equal(new[] { "tests/RetentionTests.cs" }, saved.FixtureFiles);
        Assert.Equal(second with { FixtureFiles = null }, saved with { FixtureFiles = null });
    }

    [Fact]
    public async Task Version_16_upgrade_preserves_legacy_task_without_evidence()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "Legacy", PbiSnapshot.Create("t"));
        var original = Assert.Single(await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Old", "Unchanged", ["AC1"], ["src"], BlockedOn: "dependency", BlockedReason: "waiting")]));
        SqliteConnection.ClearAllPools();
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV17 + "PRAGMA user_version = 16;";
            await cmd.ExecuteNonQueryAsync();
        }
        Assert.Equal(16, await UserVersionAsync());
        var upgraded = await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
        var task = Assert.Single(await upgraded.ListTasksAsync(run.Id));
        Assert.Equal(original.Number, task.Number);
        Assert.Equal(original.Plan, task.Plan);
        Assert.Equal(original.Title, task.Title);
        Assert.Equal(original.Description, task.Description);
        Assert.Equal(original.Criteria, task.Criteria);
        Assert.Equal(original.Areas, task.Areas);
        Assert.Equal(original.State, task.State);
        Assert.Equal(original.BlockedOn, task.BlockedOn);
        Assert.Equal(original.BlockedReason, task.BlockedReason);
        Assert.Null(task.Evidence);
    }

    [Fact]
    public async Task Version_17_queue_defaults_to_unheld_and_holds_survive_reopening()
    {
        var store = await OpenAsync();
        var queued = await store.AddRunAsync("text", "Legacy queued run", PbiSnapshot.Create("t"));
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = DropV18 + "PRAGMA user_version = 17;";
            await cmd.ExecuteNonQueryAsync();
        }

        var upgraded = await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal(queued, await upgraded.GetRunAsync(queued.Id));
        var held = queued with { IsHeld = true };
        Assert.Equal(held, await upgraded.SetRunHeldAsync(queued.Id, true));

        var reopened = await OpenAsync();
        await reopened.FailInterruptedRunsAsync("factory restarted");
        Assert.Equal(held, Assert.Single(await reopened.ListRunsAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetRunStateAsync(queued.Id, RunState.Running));
        Assert.Equal(held, await reopened.GetRunAsync(queued.Id));

        Assert.False((await reopened.SetRunStateAsync(queued.Id, RunState.Stopped)).IsHeld);
        Assert.Null(await reopened.SetRunHeldAsync(queued.Id, true));
        Assert.False((await reopened.SetRunStateAsync(queued.Id, RunState.Queued)).IsHeld);
    }

    [Fact]
    public async Task Version_21_preserves_each_send_back_unless_its_destination_has_committed_routing()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Mixed panel modes", PbiSnapshot.Create("t"));
        await first.AddTasksAsync(run.Id, 1, [new TaskDraft("Legacy task", "Preserve me", ["AC1"], ["src"])]);
        await first.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("build", true, 0, TimeSpan.FromSeconds(2))]);
        for (var round = 1; round <= 3; round++)
            await first.AddReviewDecisionAsync(run.Id, new ReviewDecision(round, ReviewAction.SendBack, [], ["1:0"], null));

        foreach (var (round, state) in new[] { (1, ExecutionState.Succeeded), (3, ExecutionState.Succeeded), (4, ExecutionState.Failed) })
        {
            var e = await first.AddExecutionAsync(run.Id, ReviewerRoutingRound.Stage, "factory", "");
            await first.AppendOutputAsync(e.Id, ReviewerRoutingRound.OutputKind,
                System.Text.Json.JsonSerializer.Serialize(new ReviewerRoutingRound(round, [])));
            await first.FinishExecutionAsync(e.Id, state, 0, 0, null);
        }
        var executions = await first.ListExecutionsAsync(run.Id);
        await first.AddReviewAsync(run.Id, new Review(1, executions[0].Id, true, "legacy review", [], []));
        var repairRun = await first.AddRunAsync("text", "Automatic repair", PbiSnapshot.Create("t"));
        await first.SetRunStateAsync(repairRun.Id, RunState.Running);
        Assert.True(await first.TryAllocateAutomaticFinalReviewRepairAsync(repairRun.Id, 1, 3,
            ["1:0"], [new TaskDraft("Fix task", "Repair finding", ["AC1"], ["src"])], "automatic"));
        var allocation = (await first.GetAutomaticFinalReviewRepairAsync(repairRun.Id))!;
        Assert.Equal(repairRun.Id, allocation.RunId);
        Assert.Equal(1, allocation.Round);
        Assert.True(allocation.DecisionId > 0);
        async Task AssertRepairPreserved(SqliteRunStore store)
        {
            Assert.Equal(allocation, await store.GetAutomaticFinalReviewRepairAsync(repairRun.Id));
            var task = Assert.Single(await store.ListTasksAsync(repairRun.Id));
            Assert.Equal(allocation.TaskNumber, task.Number);
            Assert.Equal("Fix task", task.Title);
            Assert.Equal(allocation.Round, task.FixRound);
            var decision = Assert.Single(await store.ListReviewDecisionsAsync(repairRun.Id));
            Assert.Equal(allocation.Round, decision.Round);
            Assert.Equal(ReviewAction.SendBack, decision.Action);
            Assert.Equal("automatic", decision.Note);
            await using var connection = RawConnection();
            await connection.OpenAsync();
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM automatic_final_review_repairs a JOIN tasks t ON t.run_id = a.run_id AND t.number = a.task_number JOIN review_decisions d ON d.id = a.decision_id AND d.run_id = a.run_id AND d.round = a.round WHERE a.run_id = $run AND d.id = $decision";
            cmd.Parameters.AddWithValue("$run", repairRun.Id);
            cmd.Parameters.AddWithValue("$decision", allocation.DecisionId);
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
        }
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers; DROP TABLE final_verification_enrollments; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; DROP TABLE legacy_review_round_evidence; PRAGMA user_version = 21;";
            await cmd.ExecuteNonQueryAsync();
        }

        var upgraded = await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
        await AssertRepairPreserved(upgraded);
        Assert.Equal(new[] { new LegacyReviewRoundEvidence(2, false), new LegacyReviewRoundEvidence(4, false) },
            await upgraded.ListLegacyReviewRoundEvidenceAsync(run.Id));
        await upgraded.RecordEmptyLegacyReviewRoundAsync(run.Id, 4);
        var reopened = await OpenAsync();
        await AssertRepairPreserved(reopened);
        Assert.Equal(new[] { new LegacyReviewRoundEvidence(2, false), new LegacyReviewRoundEvidence(4, true) },
            await reopened.ListLegacyReviewRoundEvidenceAsync(run.Id));
        Assert.Equal(new[] { 1, 3 }, (await ReviewerRoutingRound.ListCommittedAsync(reopened, run.Id)).Select(r => r.Round));
        Assert.Equal("legacy review", Assert.Single(await reopened.ListReviewsAsync(run.Id)).Summary);
        Assert.Equal("Legacy task", Assert.Single(await reopened.ListTasksAsync(run.Id)).Title);
        Assert.Equal("build", Assert.Single(await reopened.ListVerifyResultsAsync(run.Id)).Name);
        Assert.Equal(executions.Select(e => e.Id), (await reopened.ListExecutionsAsync(run.Id)).Select(e => e.Id));
        Assert.Equal(3, (await reopened.ListReviewDecisionsAsync(run.Id)).Count);
        Assert.False((await reopened.GetRunAsync(run.Id))!.FinalVerificationEnrolled);
        Assert.Null(await reopened.GetFinalVerificationEnrollmentAsync(run.Id));
    }

    [Fact]
    public async Task Version_22_evidence_remains_visible_without_claiming_a_completion()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Legacy display", PbiSnapshot.Create("t"));
        await using (var conn = RawConnection())
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals;
                ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers;
                ALTER TABLE legacy_review_round_evidence DROP COLUMN completed;
                INSERT INTO legacy_review_round_evidence (run_id, round) VALUES ($run, 2);
                PRAGMA user_version = 22;
                """;
            cmd.Parameters.AddWithValue("$run", run.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        var upgraded = await OpenAsync();
        Assert.Equal(32, await UserVersionAsync());
        Assert.Equal(new LegacyReviewRoundEvidence(2, false),
            Assert.Single(await upgraded.ListLegacyReviewRoundEvidenceAsync(run.Id)));
    }

    [Fact]
    public async Task Pr_outcome_is_written_replaced_and_read_back()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("t"));
        var created = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero);
        var synced = new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);
        Assert.Null(await store.GetPrOutcomeAsync(run.Id));

        var active = new PrOutcome(run.Id, "active", created, null, null, null, null, null, null, false, synced);
        await store.UpsertPrOutcomeAsync(active);
        Assert.Equal(active, await store.GetPrOutcomeAsync(run.Id));

        var done = new PrOutcome(run.Id, "completed", created, created.AddDays(1), false, 2, 10, 3, 77, true, synced.AddDays(1));
        await store.UpsertPrOutcomeAsync(done);

        Assert.Equal(done, await store.GetPrOutcomeAsync(run.Id));
        Assert.Equal([done], await store.ListPrOutcomesAsync());
    }
}
