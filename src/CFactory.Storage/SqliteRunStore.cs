using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore(string dbPath, TimeProvider time) : IRunStore, IAlreadySatisfiedStore, IBenchStore, IAutomaticFinalReviewRepairStore, ITaskRecoveryStore, ITaskRecoveryClaimStore, ITaskRecoveryFinalizationStore, IHandoffRecoveryStore, IPassHistoryStore, IFinalVerificationEnrollmentStore, IFinalVerificationStore, IExternalCompletionStore, IRunDetailReviewReader, IRuleSnapshotStore, IRequestPolicyStore, IReviewVerdictStore, IArtifactPolicyStore, IPanelRepairAssignmentReader, IAsyncDisposable
{
    private const string RunColumns =
        "id, source, title, snapshot_text, snapshot_sha256, state, failure_reason, created_at, started_at, finished_at, "
        + "repo, repo_path, branch, worktree_path, commit_sha, changed_files, proceeds_from, pr_id, pr_url, resume_at, metrics_recorded, base_commit, bench_id, agent_backend, hosting_provider, github_repository, is_held, EXISTS(SELECT 1 FROM final_verification_enrollments f WHERE f.run_id = runs.id)";

    private const string ExecutionColumns =
        "id, run_id, stage, role, model, state, started_at, finished_at, input_tokens, output_tokens, error, attempt, task, "
        + "cache_creation_tokens, cache_read_tokens, cost_usd, turns, api_duration_ms, agent_backend, provider";

    private const string TaskColumns =
        "number, plan, title, description, criteria, areas, state, commit_sha, changed_files, fix_round, explanation, lines_added, lines_removed, blocked_on, blocked_reason, evidence, assigned_blockers";

    private static readonly JsonSerializerOptions FindingJson = new(JsonSerializerDefaults.Web);

    private sealed record StoredEvidence(string File, int? Line, string Note);

    private sealed record StoredCriterionResult(string Id, bool Met, string Reason,
        StoredEvidence[]? Evidence = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MissingExecutionEvidence = false);

    private sealed record StoredFinding(string Severity, string? Rule, string? File, int? Line, string Problem, string? Fix,
        string? Criterion = null, string? Origin = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? History = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OrdinaryCriterionEvidence? CriterionEvidence = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CriterionDemotionReason = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grounding = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReviewRecheck? Recheck = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReviewPlanConflict? PlanConflict = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool MissingExecutionEvidence = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RepairTest = null);

    private sealed record StoredCriterion(string Id, string Text, string? Source, string Check, string? How,
        VerificationPlan? Verification = null);

    private sealed record StoredGap(string Severity, string? Criterion, string Problem, string? Assumption, bool Accepted);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

    public async Task InitializeAsync()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await _writeLock.WaitAsync();
        try
        {
            await using var conn = await OpenAsync();
            await ExecAsync(conn, "PRAGMA journal_mode=WAL");
            await ExecAsync(conn, Schema.Create);
            await UpgradeAsync(conn);
            await ExecAsync(conn, Schema.PassHistory);
        }
        finally { _writeLock.Release(); }
    }

    private static async Task UpgradeAsync(SqliteConnection conn)
    {
        // IMMEDIATE takes the write lock up front, so a second process waits on the busy timeout,
        // then reads user_version 1 and skips the upgrade instead of failing with SQLITE_BUSY_SNAPSHOT.
        await ExecAsync(conn, "BEGIN IMMEDIATE");
        try
        {
            await using var version = Cmd(conn, "PRAGMA user_version");
            var current = (long)(await version.ExecuteScalarAsync())!;
            if (current < 1)
            {
                // A fresh database was just created from the slice-1 DDL, so the same upgrade applies to both.
                await ExecAsync(conn, Schema.UpgradeToV1 + "\nPRAGMA user_version = 1;");
            }
            if (current < 2) await ExecAsync(conn, Schema.UpgradeToV2 + "\nPRAGMA user_version = 2;");
            if (current < 3) await ExecAsync(conn, Schema.UpgradeToV3 + "\nPRAGMA user_version = 3;");
            if (current < 4) await ExecAsync(conn, Schema.UpgradeToV4 + "\nPRAGMA user_version = 4;");
            if (current < 5) await ExecAsync(conn, Schema.UpgradeToV5 + "\nPRAGMA user_version = 5;");
            if (current < 6) await ExecAsync(conn, Schema.UpgradeToV6 + "\nPRAGMA user_version = 6;");
            if (current < 7) await ExecAsync(conn, Schema.UpgradeToV7 + "\nPRAGMA user_version = 7;");
            if (current < 8) await ExecAsync(conn, Schema.UpgradeToV8 + "\nPRAGMA user_version = 8;");
            if (current < 9) await ExecAsync(conn, Schema.UpgradeToV9 + "\nPRAGMA user_version = 9;");
            if (current < 10) await ExecAsync(conn, Schema.UpgradeToV10 + "\nPRAGMA user_version = 10;");
            if (current < 11) await ExecAsync(conn, Schema.UpgradeToV11 + "\nPRAGMA user_version = 11;");
            if (current < 12) await ExecAsync(conn, Schema.UpgradeToV12 + "\nPRAGMA user_version = 12;");
            if (current < 13) await ExecAsync(conn, Schema.UpgradeToV13 + "\nPRAGMA user_version = 13;");
            if (current < 14) await ExecAsync(conn, Schema.UpgradeToV14 + "\nPRAGMA user_version = 14;");
            if (current < 15) await ExecAsync(conn, Schema.UpgradeToV15 + "\nPRAGMA user_version = 15;");
            if (current < 16) await ExecAsync(conn, Schema.UpgradeToV16 + "\nPRAGMA user_version = 16;");
            if (current < 17) await ExecAsync(conn, Schema.UpgradeToV17 + "\nPRAGMA user_version = 17;");
            if (current < 18) await ExecAsync(conn, Schema.UpgradeToV18 + "\nPRAGMA user_version = 18;");
            if (current < 19) await ExecAsync(conn, Schema.UpgradeToV19 + "\nPRAGMA user_version = 19;");
            if (current < 20) await ExecAsync(conn, Schema.UpgradeToV20 + "\nPRAGMA user_version = 20;");
            if (current < 21) await ExecAsync(conn, Schema.UpgradeToV21 + "\nPRAGMA user_version = 21;");
            if (current < 22) await ExecAsync(conn, Schema.UpgradeToV22 + "\nPRAGMA user_version = 22;");
            if (current < 23) await ExecAsync(conn, Schema.UpgradeToV23 + "\nPRAGMA user_version = 23;");
            if (current < 24) await ExecAsync(conn, Schema.UpgradeToV24 + "\nPRAGMA user_version = 24;");
            // The pre-integration #47 branch also used v25, but for external reports instead of enrollment.
            // V25 is an idempotent CREATE; ensure both v25 layouts can advance without losing rows.
            if (current <= 25) await ExecAsync(conn, Schema.UpgradeToV25 + "\nPRAGMA user_version = 25;");
            if (current < 26) await ExecAsync(conn, Schema.UpgradeToV26 + "\nPRAGMA user_version = 26;");
            if (current < 27) await ExecAsync(conn, Schema.UpgradeToV27 + "\nPRAGMA user_version = 27;");
            if (current < 28) await ExecAsync(conn, Schema.UpgradeToV28 + "\nPRAGMA user_version = 28;");

            if (current < 29) await ExecAsync(conn, Schema.UpgradeToV29 + "\nPRAGMA user_version = 29;");
            if (current <= 30) await ExecAsync(conn, Schema.UpgradeToV30 + "\nPRAGMA user_version = 30;"); // An experimental v30 predates task boundaries.
            if (current < 31)
            {
                await UpgradeFinalEvidenceAsync(conn);
                await ExecAsync(conn, "PRAGMA user_version = 31;");
            }

            if (current < 32) await ExecAsync(conn, Schema.UpgradeToV32 + "\nPRAGMA user_version = 32;");

            // Install the snapshot table and record its run boundary in the same write transaction.
            await ExecAsync(conn, Schema.RuleSnapshots);
            await ExecAsync(conn, Schema.GenerationLedger);
            await ExecAsync(conn, Schema.ArtifactPolicies);
            await ExecAsync(conn, Schema.RequestPolicies);
            await ExecAsync(conn, Schema.VerdictAudits);
            await ExecAsync(conn, Schema.FinalVerificationRetries);
            await ExecAsync(conn, Schema.PanelRepairAssignments);
            await ExecAsync(conn, Schema.HandoffRecoverySelections);
            await ExecAsync(conn, "COMMIT");
        }
        catch
        {
            await ExecAsync(conn, "ROLLBACK");
            throw;
        }
    }

    public async Task<TaskRecoveryClaim?> TryClaimTaskRecoveryAsync(long runId, int plan, int taskNumber, long executionId)
    {
        var claim = new TaskRecoveryClaim(runId, plan, taskNumber, executionId, Guid.NewGuid().ToString("N"));
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, """
                INSERT INTO task_recovery_claims (run_id, plan, task_number, execution_id, owner)
                SELECT $run, $plan, $task, $execution, $owner
                WHERE EXISTS (SELECT 1 FROM runs WHERE id = $run AND (state = 'Failed' OR
                    (state = 'NeedsClarification' AND EXISTS (SELECT 1 FROM task_checkpoints
                      WHERE run_id=$run AND plan=$plan AND task_number=$task AND execution_id=$execution))))
                  AND EXISTS (SELECT 1 FROM tasks WHERE run_id = $run AND number = $task AND plan = $plan AND state = 'Failed')
                  AND $plan = (SELECT MAX(plan) FROM tasks WHERE run_id = $run)
                  AND EXISTS (SELECT 1 FROM executions WHERE id = $execution AND run_id = $run AND task = $task AND stage = 'implement' AND state = 'Failed')
                  AND $execution = (SELECT MAX(id) FROM executions WHERE run_id = $run AND task = $task AND stage = 'implement')
                ON CONFLICT(run_id) DO NOTHING
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$plan", plan);
            cmd.Parameters.AddWithValue("$task", taskNumber);
            cmd.Parameters.AddWithValue("$execution", executionId);
            cmd.Parameters.AddWithValue("$owner", claim.Owner);
            return await cmd.ExecuteNonQueryAsync() == 1 ? claim : null;
        });
    }

    public async Task<bool> ReleaseTaskRecoveryClaimAsync(TaskRecoveryClaim claim)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, """
                DELETE FROM task_recovery_claims
                WHERE run_id = $run AND plan = $plan AND task_number = $task AND execution_id = $execution AND owner = $owner
                """);
            cmd.Parameters.AddWithValue("$run", claim.RunId);
            cmd.Parameters.AddWithValue("$plan", claim.Plan);
            cmd.Parameters.AddWithValue("$task", claim.TaskNumber);
            cmd.Parameters.AddWithValue("$execution", claim.ExecutionId);
            cmd.Parameters.AddWithValue("$owner", claim.Owner);
            return await cmd.ExecuteNonQueryAsync() == 1;
        });
    }

    public async Task SaveTaskCheckpointAsync(TaskCheckpoint checkpoint)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, """
                INSERT INTO task_checkpoints (run_id, plan, task_number, execution_id, workspace_json, failure_kind, diagnostic)
                SELECT $run, $plan, $task, $execution, $workspace, $kind, $diagnostic
                WHERE EXISTS (SELECT 1 FROM tasks WHERE run_id = $run AND number = $task AND plan = $plan)
                  AND EXISTS (SELECT 1 FROM executions WHERE id = $execution AND run_id = $run AND task = $task)
                """);
            cmd.Parameters.AddWithValue("$run", checkpoint.RunId);
            cmd.Parameters.AddWithValue("$plan", checkpoint.Plan);
            cmd.Parameters.AddWithValue("$task", checkpoint.TaskNumber);
            cmd.Parameters.AddWithValue("$execution", checkpoint.ExecutionId);
            cmd.Parameters.AddWithValue("$workspace", JsonSerializer.Serialize(checkpoint.Workspace));
            cmd.Parameters.AddWithValue("$kind", checkpoint.FailureKind);
            cmd.Parameters.AddWithValue("$diagnostic", (object?)checkpoint.Diagnostic ?? DBNull.Value);
            if (await cmd.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("Checkpoint source task, plan or execution does not match.");
            return 0;
        });
    }

    public async Task<TaskCheckpoint?> GetTaskCheckpointAsync(long runId, int plan, int taskNumber, long executionId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT workspace_json, failure_kind, diagnostic FROM task_checkpoints
            WHERE run_id = $run AND plan = $plan AND task_number = $task AND execution_id = $execution
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$plan", plan);
        cmd.Parameters.AddWithValue("$task", taskNumber);
        cmd.Parameters.AddWithValue("$execution", executionId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        var workspace = JsonSerializer.Deserialize<WorkspaceCheckpoint>(reader.GetString(0))
            ?? throw new InvalidOperationException("Invalid checkpoint workspace identity.");
        return new TaskCheckpoint(runId, plan, taskNumber, executionId, workspace, reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public async Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot,
        string? repo = null, string? repoPath = null, long? proceedsFrom = null,
        string agentBackend = AgentBackends.ClaudeCode, string hostingProvider = GitHosting.AzureDevOps,
        string? githubRepository = null)
        => await AddRunCoreAsync(source, title, snapshot, repo, repoPath, proceedsFrom, agentBackend, hostingProvider, githubRepository, null);

    public Task<Run> AddEnrolledRunAsync(string source, string title, PbiSnapshot snapshot, string repo, string repoPath,
        IReadOnlyList<VerifyCommand> commands, long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode,
        string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null)
        => AddRunCoreAsync(source, title, snapshot, repo, repoPath, proceedsFrom, agentBackend, hostingProvider, githubRepository,
            EnrollmentJson(commands, repo, repoPath));

    private async Task<Run> AddRunCoreAsync(string source, string title, PbiSnapshot snapshot, string? repo, string? repoPath,
        long? proceedsFrom, string agentBackend, string hostingProvider, string? githubRepository, string? enrollment)
    {
        return await WriteAsync(async conn =>
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var cmd = Cmd(conn,
                """
                INSERT INTO runs (source, title, snapshot_text, snapshot_sha256, state, created_at, repo, repo_path, proceeds_from, metrics_recorded, agent_backend, hosting_provider, github_repository)
                VALUES ($source, $title, $text, $sha, $state, $now, $repo, $repoPath, $proceedsFrom, 1, $backend, $hosting, $github)
                RETURNING id
                """);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$text", snapshot.Text);
            cmd.Parameters.AddWithValue("$sha", snapshot.Sha256);
            cmd.Parameters.AddWithValue("$state", RunState.Queued.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$repo", (object?)repo ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$repoPath", (object?)repoPath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$proceedsFrom", (object?)proceedsFrom ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$backend", agentBackend);
            cmd.Parameters.AddWithValue("$hosting", hostingProvider);
            cmd.Parameters.AddWithValue("$github", (object?)githubRepository ?? DBNull.Value);
            cmd.Transaction = tx;
            var id = (long)(await cmd.ExecuteScalarAsync())!;
            if (enrollment is not null) await InsertEnrollmentAsync(conn, tx, id, enrollment);
            await tx.CommitAsync();
            return (await GetRunAsync(conn, id))!;
        });
    }

    public async Task<Run?> GetRunAsync(long id)
    {
        await using var conn = await OpenAsync();
        return await GetRunAsync(conn, id);
    }

    public async Task<IReadOnlyList<Run>> ListRunsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {RunColumns} FROM runs ORDER BY id");
        var list = new List<Run>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadRun(r));
        return list;
    }

    public Task<Run?> SetRunHeldAsync(long id, bool isHeld) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn,
            $"UPDATE runs SET is_held = $held WHERE id = $id AND state = 'Queued' RETURNING {RunColumns}");
        cmd.Parameters.AddWithValue("$held", isHeld);
        cmd.Parameters.AddWithValue("$id", id);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadRun(reader) : null;
    });

    public async Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null)
    {
        return await WriteAsync(async conn =>
        {
            var current = await GetRunAsync(conn, id) ?? throw new KeyNotFoundException($"Run {id} not found.");
            if (!RunTransitions.CanTransition(current.State, state))
                throw new InvalidOperationException($"Illegal run transition {current.State} -> {state} for run {id}.");

            var now = Now();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var cmd = Cmd(conn,
                """
                UPDATE runs SET
                    state = $state,
                    failure_reason = $reason,
                    started_at = CASE WHEN $state = 'Running' AND started_at IS NULL THEN $now ELSE started_at END,
                    finished_at = CASE WHEN $state IN ('Succeeded', 'Failed', 'Stopped', 'NeedsClarification') THEN $now ELSE finished_at END,
                    resume_at = NULL,
                    is_held = 0
                WHERE id = $id AND ($state <> 'Running' OR is_held = 0)
                """);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$reason", (object?)failureReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Transaction = tx;
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new InvalidOperationException($"Held run {id} cannot start until it is unheld.");
            if (current.State == RunState.Paused && state != RunState.Paused)
                await ClosePausesAsync(conn, tx, id, now);
            await tx.CommitAsync();
            return (await GetRunAsync(conn, id))!;
        });
    }

    private static async Task ClosePausesAsync(SqliteConnection conn, SqliteTransaction tx, long id, string now)
    {
        await using var close = Cmd(conn,
            "UPDATE run_pauses SET resumed_at = $now WHERE run_id = $id AND resumed_at IS NULL");
        close.Transaction = tx;
        close.Parameters.AddWithValue("$now", now);
        close.Parameters.AddWithValue("$id", id);
        await close.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<RunPause>> ListPausesAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT run_id, paused_at, resumed_at, reason FROM run_pauses WHERE run_id = $id ORDER BY rowid");
        cmd.Parameters.AddWithValue("$id", runId);
        var list = new List<RunPause>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new RunPause(r.GetInt64(0), ParseTime(r.GetString(1)),
                r.IsDBNull(2) ? null : ParseTime(r.GetString(2)), r.GetString(3)));
        return list;
    }

    public async Task AddInterventionAsync(long runId, string kind, string? note = null)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, "INSERT INTO interventions (run_id, kind, at, note) VALUES ($r, $k, $at, $n)");
            cmd.Parameters.AddWithValue("$r", runId);
            cmd.Parameters.AddWithValue("$k", kind);
            cmd.Parameters.AddWithValue("$at", Now());
            cmd.Parameters.AddWithValue("$n", (object?)note ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
    }

    public async Task<IReadOnlyList<Intervention>> ListInterventionsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT id, run_id, kind, at, note FROM interventions WHERE run_id = $id ORDER BY id");
        cmd.Parameters.AddWithValue("$id", runId);
        var list = new List<Intervention>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new Intervention(r.GetInt64(0), r.GetInt64(1), r.GetString(2), ParseTime(r.GetString(3)),
                r.IsDBNull(4) ? null : r.GetString(4)));
        return list;
    }

    public async Task<Run> PauseRunAsync(long id, DateTimeOffset resumeAt)
    {
        return await WriteAsync(async conn =>
        {
            var current = await GetRunAsync(conn, id) ?? throw new KeyNotFoundException($"Run {id} not found.");
            if (!RunTransitions.CanTransition(current.State, RunState.Paused))
                throw new InvalidOperationException($"Illegal run transition {current.State} -> Paused for run {id}.");
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var cmd = Cmd(conn,
                "UPDATE runs SET state = 'Paused', failure_reason = NULL, resume_at = $at WHERE id = $id");
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$at", resumeAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
            await using var open = Cmd(conn,
                "INSERT INTO run_pauses (run_id, paused_at, resumed_at, reason) VALUES ($id, $now, NULL, 'usage limit')");
            open.Transaction = tx;
            open.Parameters.AddWithValue("$id", id);
            open.Parameters.AddWithValue("$now", Now());
            await open.ExecuteNonQueryAsync();
            await tx.CommitAsync();
            return (await GetRunAsync(conn, id))!;
        });
    }

    public async Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1,
        int? task = null)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO executions (run_id, stage, role, model, state, started_at, attempt, task, agent_backend, provider)
                VALUES ($run, $stage, $role, $model, $state, $now, $attempt, $task,
                        (SELECT agent_backend FROM runs WHERE id = $run AND $role <> 'factory'),
                        (SELECT $provider FROM runs WHERE id = $run AND $role <> 'factory' AND agent_backend = 'pi'))
                RETURNING id
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$stage", stage);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$model", model);
            var separator = model.IndexOf('/');
            cmd.Parameters.AddWithValue("$provider", separator > 0 ? model[..separator] : AgentBackends.OpenAi);
            cmd.Parameters.AddWithValue("$state", ExecutionState.Running.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$attempt", attempt);
            cmd.Parameters.AddWithValue("$task", (object?)task ?? DBNull.Value);
            var id = (long)(await cmd.ExecuteScalarAsync())!;
            return (await GetExecutionAsync(conn, id))!;
        });
    }

    public Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath, string? baseCommit = null) =>
        UpdateRunAsync(id, baseCommit is null ? "branch = $a, worktree_path = $b"
            : "branch = $a, worktree_path = $b, base_commit = $base", branch, worktreePath, baseCommit);

    public Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles) =>
        UpdateRunAsync(id, "commit_sha = $a, changed_files = $b", commitSha, JsonSerializer.Serialize(changedFiles));

    public Task<Run> ClearRunWorktreeAsync(long id) => UpdateRunAsync(id, "worktree_path = NULL", null, null);

    public async Task<Run> SetRunPullRequestAsync(long id, long pullRequestId, string pullRequestUrl)
    {
        return await WriteAsync(async conn =>
        {
            var current = await GetRunAsync(conn, id) ?? throw new KeyNotFoundException($"Run {id} not found.");
            if (current.PullRequestId is not null)
                throw new InvalidOperationException($"Run {id} already has a pull request.");
            await using var cmd = Cmd(conn, "UPDATE runs SET pr_id = $pid, pr_url = $url WHERE id = $id");
            cmd.Parameters.AddWithValue("$pid", pullRequestId);
            cmd.Parameters.AddWithValue("$url", pullRequestUrl);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
            return (await GetRunAsync(conn, id))!;
        });
    }

    private async Task<Run> UpdateRunAsync(long id, string assignments, string? a, string? b, string? baseCommit = null)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, $"UPDATE runs SET {assignments} WHERE id = $id");
            cmd.Parameters.AddWithValue("$a", (object?)a ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$b", (object?)b ?? DBNull.Value);
            if (baseCommit is not null) cmd.Parameters.AddWithValue("$base", baseCommit);
            cmd.Parameters.AddWithValue("$id", id);
            if (await cmd.ExecuteNonQueryAsync() == 0) throw new KeyNotFoundException($"Run {id} not found.");
            return (await GetRunAsync(conn, id))!;
        });
    }

    public async Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO attempt_feedback (run_id, step, attempt, json, created_at, task)
                VALUES ($run, $step, $attempt, $json, $now, $task)
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$step", step);
            cmd.Parameters.AddWithValue("$attempt", feedback.Attempt);
            cmd.Parameters.AddWithValue("$json", feedback.ToJson());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$task", (object?)task ?? DBNull.Value);
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }
            return 0;
        });
    }

    public async Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(
        long runId, string? step = null, int? task = null) =>
        [.. (await ReadFeedbackAsync(runId, step, task)).Select(f => (f.Step, f.Feedback))];

    public Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId) => ReadFeedbackAsync(runId, null, null);

    private async Task<IReadOnlyList<StoredFeedback>> ReadFeedbackAsync(long runId, string? step, int? task)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            """
            SELECT step, task, json, id FROM attempt_feedback
            WHERE run_id = $run AND ($step IS NULL OR step = $step) AND ($task IS NULL OR task = $task)
            ORDER BY id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$step", (object?)step ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$task", (object?)task ?? DBNull.Value);
        var list = new List<StoredFeedback>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new StoredFeedback(r.GetString(0), r.IsDBNull(1) ? null : r.GetInt32(1), AttemptFeedback.FromJson(r.GetString(2)))
            { Id = r.GetInt64(3) });
        return list;
    }

    public async Task<long> AddReviewAsync(long runId, Review review)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO reviews (run_id, attempt, execution_id, approved, summary, rules, findings, created_at, task, criteria,
                                     reviewer, round, model, status)
                VALUES ($run, $attempt, $execution, $approved, $summary, $rules, $findings, $now, $task, $criteria,
                        $reviewer, $round, $model, $status)
                RETURNING id
                """);
            cmd.Parameters.AddWithValue("$reviewer", (object?)review.Reviewer ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$round", (object?)review.Round ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)review.Model ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$status", (object?)review.Status?.ToString() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$criteria", JsonSerializer.Serialize(
                review.Criteria.Select(c => new StoredCriterionResult(c.Id, c.Met, c.Reason,
                    c.Evidence.Select(e => new StoredEvidence(e.File, e.Line, e.Note)).ToArray(), c.MissingExecutionEvidence)), FindingJson));
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$attempt", review.Attempt);
            cmd.Parameters.AddWithValue("$execution", review.ExecutionId);
            cmd.Parameters.AddWithValue("$approved", review.Approved ? 1 : 0);
            cmd.Parameters.AddWithValue("$summary", review.Summary);
            cmd.Parameters.AddWithValue("$rules", JsonSerializer.Serialize(review.Rules));
            cmd.Parameters.AddWithValue("$findings", JsonSerializer.Serialize(
                review.Findings.Select(f => new StoredFinding(f.Severity.ToString().ToLowerInvariant(),
                    f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion, f.Origin, f.History,
                    f.CriterionEvidence, f.CriterionDemotionReason, f.Grounding, f.Recheck, f.PlanConflict, f.MissingExecutionEvidence, f.RepairTest)), FindingJson));
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$task", (object?)review.Task ?? DBNull.Value);
            try { return (long)(await cmd.ExecuteScalarAsync())!; }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }
        });
    }

    public async Task<IReadOnlyList<Review>> ListReviewsAsync(long runId) =>
        [.. (await ReadReviewRowsAsync(runId, forDisplay: false)).Select(row => row.Review)];

    public Task<IReadOnlyList<RunDetailReview>> ListRunDetailReviewsAsync(long runId) =>
        ReadReviewRowsAsync(runId, forDisplay: true);

    private async Task<IReadOnlyList<RunDetailReview>> ReadReviewRowsAsync(long runId, bool forDisplay)
    {
        await using var conn = await OpenAsync();
        return await ReadReviewRowsAsync(conn, runId, forDisplay);
    }

    private static async Task<IReadOnlyList<Review>> ListReviewsAsync(SqliteConnection conn, long runId) =>
        [.. (await ReadReviewRowsAsync(conn, runId, forDisplay: false)).Select(row => row.Review)];

    private static async Task<IReadOnlyList<RunDetailReview>> ReadReviewRowsAsync(SqliteConnection conn, long runId, bool forDisplay)
    {
        await using var cmd = Cmd(conn,
            "SELECT attempt, execution_id, approved, summary, rules, findings, created_at, task, criteria, id, reviewer, round, model, status FROM reviews WHERE run_id = $run ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<RunDetailReview>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            var findings = forDisplay ? ReadDisplayFindings(Text(r, 5)) : JsonSerializer.Deserialize<StoredFinding[]>(r.GetString(5), FindingJson)!
                .Select(f => new ReviewFinding(Enum.Parse<RuleSeverity>(f.Severity, ignoreCase: true),
                    f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion, f.Origin) { History = f.History,
                        CriterionEvidence = f.CriterionEvidence, CriterionDemotionReason = f.CriterionDemotionReason, Grounding = f.Grounding, Recheck = f.Recheck, PlanConflict = f.PlanConflict,
                        MissingExecutionEvidence = f.MissingExecutionEvidence, RepairTest = f.RepairTest })
                .ToList();
            DateTimeOffset? recordedAt = forDisplay
                ? (DateTimeOffset.TryParse(Text(r, 6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null)
                : ParseTime(r.GetString(6));
            // Only an absent legacy status allows display to fall back to the stored approval bit.
            var rawStatus = Text(r, 13);
            var status = forDisplay ? ReadDisplayStatus(rawStatus)
                : rawStatus is null ? (ReviewStatus?)null : Enum.Parse<ReviewStatus>(rawStatus);
            var review = new Review(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2) != 0, r.GetString(3),
                JsonSerializer.Deserialize<string[]>(r.GetString(4))!, findings ?? [], recordedAt.GetValueOrDefault(),
                r.IsDBNull(7) ? null : r.GetInt32(7),
                JsonSerializer.Deserialize<StoredCriterionResult[]>(r.GetString(8), FindingJson)!
                    .Select(c => new CriterionResult(c.Id, c.Met, c.Reason,
                        (c.Evidence ?? []).Select(e => new CriterionEvidence(e.File, e.Line, e.Note ?? "")).ToList())
                        { MissingExecutionEvidence = c.MissingExecutionEvidence }).ToList())
            {
                Id = r.GetInt64(9),
                Reviewer = Text(r, 10),
                Round = r.IsDBNull(11) ? null : r.GetInt32(11),
                Model = Text(r, 12),
                Status = status,
            };
            list.Add(new(review, recordedAt, FindingsUnavailable: findings is null, StatusUnavailable: rawStatus is not null && status is null));
        }
        return list;
    }

    public async Task ReplaceVerifyResultsAsync(long runId, IReadOnlyList<VerifyResult> results)
    {
        await WriteAsync(async conn =>
        {
            await ExecAsync(conn, "BEGIN IMMEDIATE");
            try
            {
                await using (var del = Cmd(conn, "DELETE FROM verify_results WHERE run_id = $run"))
                {
                    del.Parameters.AddWithValue("$run", runId);
                    await del.ExecuteNonQueryAsync();
                }
                for (var i = 0; i < results.Count; i++)
                {
                    await using var cmd = Cmd(conn,
                        "INSERT INTO verify_results (run_id, seq, name, passed, exit_code, duration_ms) VALUES ($run, $seq, $name, $passed, $exit, $ms)");
                    cmd.Parameters.AddWithValue("$run", runId);
                    cmd.Parameters.AddWithValue("$seq", i);
                    cmd.Parameters.AddWithValue("$name", results[i].Name);
                    cmd.Parameters.AddWithValue("$passed", results[i].Passed ? 1 : 0);
                    cmd.Parameters.AddWithValue("$exit", (object?)results[i].ExitCode ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$ms", (long)results[i].Duration.TotalMilliseconds);
                    try { await cmd.ExecuteNonQueryAsync(); }
                    catch (SqliteException e) when (e.SqliteErrorCode == 19)
                    {
                        throw new KeyNotFoundException($"Run {runId} not found.", e);
                    }
                }
                await ExecAsync(conn, "COMMIT");
            }
            catch
            {
                await ExecAsync(conn, "ROLLBACK");
                throw;
            }
            return 0;
        });
    }

    public async Task<IReadOnlyList<VerifyResult>> ListVerifyResultsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT name, passed, exit_code, duration_ms FROM verify_results WHERE run_id = $run ORDER BY seq");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<VerifyResult>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new VerifyResult(r.GetString(0), r.GetInt64(1) != 0, r.IsDBNull(2) ? null : r.GetInt32(2),
                TimeSpan.FromMilliseconds(r.GetInt64(3))));
        return list;
    }

    public async Task AddSpecificationAsync(long runId, Specification specification)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO specifications (run_id, execution_id, outcome, summary, criteria, gaps, areas, created_at)
                VALUES ($run, $execution, $outcome, $summary, $criteria, $gaps, $areas, $now)
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$execution", specification.ExecutionId);
            cmd.Parameters.AddWithValue("$outcome", OutcomeToText(specification.Outcome));
            cmd.Parameters.AddWithValue("$summary", specification.Summary);
            cmd.Parameters.AddWithValue("$criteria", JsonSerializer.Serialize(
                specification.Criteria.Select(c => new StoredCriterion(c.Id, c.Text, c.Source,
                    c.Check.ToString().ToLowerInvariant(), c.How, c.Verification)), FindingJson));
            cmd.Parameters.AddWithValue("$gaps", JsonSerializer.Serialize(
                specification.Gaps.Select(g => new StoredGap(g.Severity.ToString().ToLowerInvariant(),
                    g.Criterion, g.Problem, g.Assumption, g.Accepted)), FindingJson));
            cmd.Parameters.AddWithValue("$areas", JsonSerializer.Serialize(specification.Areas, FindingJson));
            cmd.Parameters.AddWithValue("$now", Now());
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19 && e.SqliteExtendedErrorCode == 1555)
            {
                throw new InvalidOperationException($"Run {runId} already has a specification.", e);
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }
            return 0;
        });
    }

    public async Task<Specification?> GetSpecificationAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT execution_id, outcome, summary, criteria, gaps, areas, created_at FROM specifications WHERE run_id = $run");
        cmd.Parameters.AddWithValue("$run", runId);
        await using var r = await cmd.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return null;

        var criteria = JsonSerializer.Deserialize<StoredCriterion[]>(r.GetString(3), FindingJson)!
            .Select(c => new Criterion(c.Id, c.Text, c.Source, Enum.Parse<CriterionCheck>(c.Check, ignoreCase: true), c.How, c.Verification))
            .ToList();
        var gaps = JsonSerializer.Deserialize<StoredGap[]>(r.GetString(4), FindingJson)!
            .Select(g => new Gap(Enum.Parse<GapSeverity>(g.Severity, ignoreCase: true),
                g.Criterion, g.Problem, g.Assumption, g.Accepted))
            .ToList();
        var areas = JsonSerializer.Deserialize<ExpectedArea[]>(r.GetString(5), FindingJson)!.ToList();
        return new Specification(r.GetInt64(0), OutcomeFromText(r.GetString(1)), r.GetString(2),
            criteria, gaps, areas, ParseTime(r.GetString(6)));
    }

    private static string OutcomeToText(SpecificationOutcome outcome) => outcome switch
    {
        SpecificationOutcome.Clear => "clear",
        SpecificationOutcome.NeedsClarification => "needs-clarification",
        SpecificationOutcome.Proceeded => "proceeded",
        _ => throw new ArgumentOutOfRangeException(nameof(outcome), outcome, null),
    };

    private static SpecificationOutcome OutcomeFromText(string text) => text switch
    {
        "clear" => SpecificationOutcome.Clear,
        "needs-clarification" => SpecificationOutcome.NeedsClarification,
        "proceeded" => SpecificationOutcome.Proceeded,
        _ => throw new InvalidOperationException($"Unknown specification outcome '{text}'."),
    };

    public Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) =>
        WriteTasksAsync(runId, plan, drafts, replacePending: false);

    public Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) =>
        WriteTasksAsync(runId, plan, drafts, replacePending: true, replaceBlocked: true);

    public Task<IReadOnlyList<PlanTask>> ReplaceTasksAsync(long runId, int plan, IReadOnlyList<int> replaceNumbers,
        IReadOnlyList<TaskDraft> drafts) =>
        WriteTasksAsync(runId, plan, drafts, replacePending: true, replaceNumbers);

    private async Task<IReadOnlyList<PlanTask>> WriteTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts,
        bool replacePending, IReadOnlyList<int>? replaceNumbers = null, bool replaceBlocked = false)
    {
        return await WriteAsync(async conn =>
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            var numbers = await WriteTaskRowsAsync(conn, tx, runId, plan, drafts, replacePending, replaceNumbers, replaceBlocked);
            await tx.CommitAsync();
            return (IReadOnlyList<PlanTask>)[.. (await ListTasksAsync(conn, runId)).Where(t => numbers.Contains(t.Number))];
        });
    }

    private async Task<IReadOnlyList<int>> WriteTaskRowsAsync(SqliteConnection conn, SqliteTransaction tx,
        long runId, int plan, IReadOnlyList<TaskDraft> drafts, bool replacePending,
        IReadOnlyList<int>? replaceNumbers, bool replaceBlocked)
    {
            var now = Now();
            if (replacePending)
            {
                await using var replace = Cmd(conn,
                    "UPDATE tasks SET state = $replaced, finished_at = $now WHERE run_id = $run AND (state = $pending OR state = $blocked)");
                replace.Transaction = tx;
                replace.Parameters.AddWithValue("$replaced", TaskState.Replaced.ToString());
                replace.Parameters.AddWithValue("$pending", TaskState.Pending.ToString());
                // Only a re-plan replaces Blocked tasks; a retry keeps them (the impossible state never matches).
                replace.Parameters.AddWithValue("$blocked", (replaceBlocked ? TaskState.Blocked : TaskState.Pending).ToString());
                replace.Parameters.AddWithValue("$now", now);
                replace.Parameters.AddWithValue("$run", runId);
                await replace.ExecuteNonQueryAsync();

                foreach (var number in replaceNumbers ?? [])
                {
                    await using var one = Cmd(conn,
                        "UPDATE tasks SET state = $replaced, finished_at = $now WHERE run_id = $run AND number = $number");
                    one.Transaction = tx;
                    one.Parameters.AddWithValue("$replaced", TaskState.Replaced.ToString());
                    one.Parameters.AddWithValue("$now", now);
                    one.Parameters.AddWithValue("$run", runId);
                    one.Parameters.AddWithValue("$number", number);
                    await one.ExecuteNonQueryAsync();
                }
            }

            var numbers = new List<int>();
            foreach (var draft in drafts)
            {
                await using var cmd = Cmd(conn,
                    """
                    INSERT INTO tasks (run_id, number, plan, title, description, criteria, areas, state, created_at, fix_round,
                                       blocked_on, blocked_reason, evidence, assigned_blockers)
                    VALUES ($run, (SELECT COALESCE(MAX(number), 0) + 1 FROM tasks WHERE run_id = $run),
                            $plan, $title, $description, $criteria, $areas, $state, $now, $fixRound,
                            $blockedOn, $blockedReason, $evidence, $blockers)
                    RETURNING number
                    """);
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$run", runId);
                cmd.Parameters.AddWithValue("$plan", plan);
                cmd.Parameters.AddWithValue("$title", draft.Title);
                cmd.Parameters.AddWithValue("$description", draft.Description);
                cmd.Parameters.AddWithValue("$criteria", JsonSerializer.Serialize(draft.Criteria, FindingJson));
                cmd.Parameters.AddWithValue("$areas", JsonSerializer.Serialize(draft.Areas, FindingJson));
                cmd.Parameters.AddWithValue("$state", (draft.BlockedOn is null ? TaskState.Pending : TaskState.Blocked).ToString());
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$fixRound", (object?)draft.FixRound ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$blockedOn", (object?)draft.BlockedOn ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$blockedReason", draft.BlockedOn is null ? DBNull.Value : (object?)draft.BlockedReason ?? DBNull.Value);

                cmd.Parameters.AddWithValue("$blockers", draft.AssignedBlockers is null ? DBNull.Value : JsonSerializer.Serialize(draft.AssignedBlockers, FindingJson));
                cmd.Parameters.AddWithValue("$evidence", draft.Evidence is null ? DBNull.Value : JsonSerializer.Serialize(draft.Evidence, FindingJson));

                int number;
                try { number = Convert.ToInt32(await cmd.ExecuteScalarAsync()); }
                catch (SqliteException e) when (e.SqliteErrorCode == 19)
                {
                    throw new KeyNotFoundException($"Run {runId} not found.", e);
                }
                numbers.Add(number);
                await WritePanelAssignmentAsync(conn, tx, runId, number, draft.PanelAssignment);
            }

            return numbers;
    }

    private static async Task WritePanelAssignmentAsync(SqliteConnection conn, SqliteTransaction? tx, long runId, int number, PanelRepairAssignment? assignment)
    {
        if (assignment is null) return;
        await using var cmd = Cmd(conn, "INSERT INTO panel_repair_assignments (run_id, task_number, findings, criterion_context) VALUES ($run, $task, $findings, $context)");
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", number);
        cmd.Parameters.AddWithValue("$findings", JsonSerializer.Serialize(assignment.Findings));
        cmd.Parameters.AddWithValue("$context", JsonSerializer.Serialize(assignment.CriterionContext));
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Returns null when no assignment was recorded, including for legacy tasks.</summary>
    public async Task<PanelRepairAssignment?> GetPanelRepairAssignmentAsync(long runId, int taskNumber)
    {
        await using var conn = await OpenAsync();
        return await ReadPanelAssignmentAsync(conn, null, runId, taskNumber);
    }

    private static async Task<PanelRepairAssignment?> ReadPanelAssignmentAsync(SqliteConnection conn, SqliteTransaction? tx, long runId, int taskNumber)
    {
        await using var cmd = Cmd(conn, "SELECT findings, criterion_context FROM panel_repair_assignments WHERE run_id = $run AND task_number = $task");
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", taskNumber);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new PanelRepairAssignment(
            JsonSerializer.Deserialize<string[]>(reader.GetString(0))!,
            JsonSerializer.Deserialize<string[]>(reader.GetString(1))!) : null;
    }

    public async Task<Run> UnblockTasksAsync(long runId, string? note)
    {
        var text = string.IsNullOrWhiteSpace(note) ? null : note;
        return await WriteAsync(async conn =>
        {
            var current = await GetRunAsync(conn, runId) ?? throw new KeyNotFoundException($"Run {runId} not found.");
            if (!RunTransitions.CanTransition(current.State, RunState.Queued))
                throw new InvalidOperationException($"Illegal run transition {current.State} -> {RunState.Queued} for run {runId}.");

            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var update = Cmd(conn,
                """
                UPDATE tasks SET state = $pending,
                    description = CASE WHEN $note IS NULL THEN description
                                       ELSE description || char(10) || char(10) || 'Developer''s note on unblock: ' || $note END
                WHERE run_id = $run AND state = $blocked
                """);
            update.Transaction = tx;
            update.Parameters.AddWithValue("$pending", TaskState.Pending.ToString());
            update.Parameters.AddWithValue("$blocked", TaskState.Blocked.ToString());
            update.Parameters.AddWithValue("$note", (object?)text ?? DBNull.Value);
            update.Parameters.AddWithValue("$run", runId);
            await update.ExecuteNonQueryAsync();

            await using var insert = Cmd(conn,
                "INSERT INTO run_unblocks (run_id, note, created_at) VALUES ($run, $note, $now)");
            insert.Transaction = tx;
            insert.Parameters.AddWithValue("$run", runId);
            insert.Parameters.AddWithValue("$note", (object?)text ?? DBNull.Value);
            insert.Parameters.AddWithValue("$now", Now());
            try { await insert.ExecuteNonQueryAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }

            await using var state = Cmd(conn, "UPDATE runs SET state = $state, failure_reason = NULL, resume_at = NULL WHERE id = $id");
            state.Transaction = tx;
            state.Parameters.AddWithValue("$state", RunState.Queued.ToString());
            state.Parameters.AddWithValue("$id", runId);
            await state.ExecuteNonQueryAsync();

            await tx.CommitAsync();
            return (await GetRunAsync(conn, runId))!;
        });
    }

    public async Task<IReadOnlyList<RunUnblock>> ListUnblocksAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT note, created_at FROM run_unblocks WHERE run_id = $run ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<RunUnblock>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new RunUnblock(Text(r, 0), ParseTime(r.GetString(1))));
        return list;
    }

    private const string PrOutcomeColumns =
        "run_id, status, created_at, closed_at, merged_as_is, human_commits, human_lines_added, human_lines_removed, revert_pr_id, final, synced_at";

    private static PrOutcome ReadPrOutcome(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), ParseTime(r.GetString(2)),
        r.IsDBNull(3) ? null : ParseTime(r.GetString(3)),
        r.IsDBNull(4) ? null : r.GetInt64(4) != 0,
        r.IsDBNull(5) ? null : r.GetInt32(5),
        r.IsDBNull(6) ? null : r.GetInt32(6),
        r.IsDBNull(7) ? null : r.GetInt32(7),
        r.IsDBNull(8) ? null : r.GetInt64(8),
        r.GetInt64(9) != 0,
        ParseTime(r.GetString(10)));

    public async Task<PrOutcome?> GetPrOutcomeAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {PrOutcomeColumns} FROM pr_outcomes WHERE run_id = $run");
        cmd.Parameters.AddWithValue("$run", runId);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadPrOutcome(r) : null;
    }

    public async Task<IReadOnlyList<PrOutcome>> ListPrOutcomesAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {PrOutcomeColumns} FROM pr_outcomes ORDER BY run_id");
        var list = new List<PrOutcome>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadPrOutcome(r));
        return list;
    }

    public async Task UpsertPrOutcomeAsync(PrOutcome o)
    {
        await WriteAsync<int>(async conn =>
        {
            await using var cmd = Cmd(conn, $"INSERT OR REPLACE INTO pr_outcomes ({PrOutcomeColumns}) VALUES ($run, $status, $created, $closed, $asis, $commits, $added, $removed, $revert, $final, $synced)");
            cmd.Parameters.AddWithValue("$run", o.RunId);
            cmd.Parameters.AddWithValue("$status", o.Status);
            cmd.Parameters.AddWithValue("$created", o.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$closed", o.ClosedAt is { } c ? c.ToString("O", CultureInfo.InvariantCulture) : DBNull.Value);
            cmd.Parameters.AddWithValue("$asis", o.MergedAsIs is { } m ? (m ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$commits", (object?)o.HumanCommits ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$added", (object?)o.HumanLinesAdded ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$removed", (object?)o.HumanLinesRemoved ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$revert", (object?)o.RevertPrId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$final", o.Final ? 1 : 0);
            cmd.Parameters.AddWithValue("$synced", o.SyncedAt.ToString("O", CultureInfo.InvariantCulture));
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
    }

    public async Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId)
    {
        await using var conn = await OpenAsync();
        return await ListTasksAsync(conn, runId);
    }

    public async Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                UPDATE tasks SET
                    state = $state,
                    finished_at = CASE WHEN $state IN ('Done', 'Failed', 'Replaced', 'Stopped') THEN $now ELSE finished_at END
                WHERE run_id = $run AND number = $number
                """);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$number", number);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Task {number} of run {runId} not found.");
            return (await GetTaskAsync(conn, runId, number))!;
        });
    }

    public async Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles,
        int? linesAdded = null, int? linesRemoved = null)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                UPDATE tasks SET state = $state, commit_sha = $commit, changed_files = $files, finished_at = $now,
                    lines_added = $added, lines_removed = $removed
                WHERE run_id = $run AND number = $number
                """);
            cmd.Parameters.AddWithValue("$added", (object?)linesAdded ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$removed", (object?)linesRemoved ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", TaskState.Done.ToString());
            cmd.Parameters.AddWithValue("$commit", commitSha);
            cmd.Parameters.AddWithValue("$files", JsonSerializer.Serialize(changedFiles, FindingJson));
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$number", number);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Task {number} of run {runId} not found.");
            return (await GetTaskAsync(conn, runId, number))!;
        });
    }

    public async Task<PlanTask> CompleteAlreadySatisfiedAsync(long runId, int task, SatisfactionRecord evidence)
    {
        return await WriteAsync(async conn =>
        {
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            await using var candidate = Cmd(conn, """
                UPDATE runs SET commit_sha = COALESCE(commit_sha, $candidate),
                    changed_files = COALESCE(changed_files, '[]')
                WHERE id = $run AND state = 'Running' AND (commit_sha IS NULL OR commit_sha = $candidate)
                """);
            candidate.Transaction = tx;
            candidate.Parameters.AddWithValue("$run", runId);
            candidate.Parameters.AddWithValue("$candidate", evidence.Candidate);
            if (await candidate.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException("The candidate changed before no-change completion.");
            await using var cmd = Cmd(conn, """
                UPDATE tasks SET state = 'Done', explanation = $evidence, commit_sha = NULL,
                    changed_files = '[]', lines_added = 0, lines_removed = 0, finished_at = $now
                WHERE run_id = $run AND number = $task AND state = 'Running' AND fix_round IS NULL
                  AND EXISTS (SELECT 1 FROM runs WHERE id = $run AND commit_sha = $candidate)
                """);
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$candidate", evidence.Candidate);
            cmd.Parameters.AddWithValue("$evidence", SatisfactionRecord.Encode(evidence));
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$task", task);
            if (await cmd.ExecuteNonQueryAsync() != 1)
                throw new InvalidOperationException($"Task {task} of run {runId} is not a running ordinary task.");
            await tx.CommitAsync();
            return (await GetTaskAsync(conn, runId, task))!;
        });
    }

    public async Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, "UPDATE tasks SET explanation = $text WHERE run_id = $run AND number = $number");
            cmd.Parameters.AddWithValue("$text", explanation);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$number", number);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Task {number} of run {runId} not found.");
            return (await GetTaskAsync(conn, runId, number))!;
        });
    }

    public async Task<AutomaticFinalReviewRepairAllocation?> GetAutomaticFinalReviewRepairAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT round, task_number, decision_id, created_at FROM automatic_final_review_repairs WHERE run_id = $run");
        cmd.Parameters.AddWithValue("$run", runId);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync()
            ? new AutomaticFinalReviewRepairAllocation(runId, r.GetInt32(0), r.GetInt32(1), r.GetInt64(2), ParseTime(r.GetString(3)))
            : null;
    }

    public Task<bool> TryAllocateAutomaticFinalReviewRepairAsync(long runId, int round, int maxReviewRounds,
        IReadOnlyList<string> selected, IReadOnlyList<TaskDraft> repairs, string note)
    {
        if (selected.Count == 0) throw new ArgumentException("Automatic repair requires selected findings.", nameof(selected));
        if (repairs.Count == 0) throw new ArgumentException("Automatic repair requires a task.", nameof(repairs));
        if (repairs.Any(r => r.BlockedOn is not null)) throw new ArgumentException("Automatic repair must be Pending.", nameof(repairs));
        return WriteAsync(async conn =>
        {
            // Serialize validation and allocation across store instances/processes as well as local callers.
            await ExecAsync(conn, "BEGIN IMMEDIATE");
            try
            {
                await using var eligible = Cmd(conn, """
                    SELECT COUNT(*) FROM runs WHERE id = $run AND state = 'Running'
                    AND NOT EXISTS (SELECT 1 FROM automatic_final_review_repairs WHERE run_id = $run)
                    AND $round = 1 + (SELECT COUNT(*) FROM review_decisions WHERE run_id = $run AND action = 'SendBack')
                    """);
                eligible.Parameters.AddWithValue("$run", runId);
                eligible.Parameters.AddWithValue("$round", round);
                if (round < 1 || round >= maxReviewRounds || (long)(await eligible.ExecuteScalarAsync())! != 1)
                {
                    await ExecAsync(conn, "ROLLBACK");
                    return false;
                }

                // Keep earlier human criterion dismissals effective in the next panel. No automatic
                // decision may create a new dismissal; finding references remain round-specific.
                await using var previous = Cmd(conn, """
                    SELECT dismissed FROM review_decisions WHERE run_id = $run AND action = 'SendBack'
                    ORDER BY id DESC LIMIT 1
                    """);
                previous.Parameters.AddWithValue("$run", runId);
                var prior = await previous.ExecuteScalarAsync() as string;
                var dismissed = (prior is null ? [] : JsonSerializer.Deserialize<List<string>>(prior) ?? [])
                    .Where(r => ReviewItemRef.Parse(r)?.Kind == ReviewItemKind.Criterion).ToList();
                var now = Now();
                await using var decision = Cmd(conn, """
                    INSERT INTO review_decisions (run_id, round, action, selected, dismissed, note, created_at)
                    VALUES ($run, $round, 'SendBack', $selected, $dismissed, $note, $now) RETURNING id
                    """);
                decision.Parameters.AddWithValue("$dismissed", JsonSerializer.Serialize(dismissed));
                decision.Parameters.AddWithValue("$run", runId);
                decision.Parameters.AddWithValue("$round", round);
                decision.Parameters.AddWithValue("$selected", JsonSerializer.Serialize(selected));
                decision.Parameters.AddWithValue("$note", note);
                decision.Parameters.AddWithValue("$now", now);
                var decisionId = (long)(await decision.ExecuteScalarAsync())!;

                int? number = null;
                foreach (var repair in repairs)
                {
                    await using var task = Cmd(conn, """
                        INSERT INTO tasks (run_id, number, plan, title, description, criteria, areas, state, created_at, fix_round, evidence)
                        VALUES ($run, (SELECT COALESCE(MAX(number), 0) + 1 FROM tasks WHERE run_id = $run),
                            (SELECT COALESCE(MAX(plan), 1) FROM tasks WHERE run_id = $run),
                            $title, $description, $criteria, $areas, 'Pending', $now, $round, $evidence) RETURNING number
                        """);
                    task.Parameters.AddWithValue("$run", runId);
                    task.Parameters.AddWithValue("$round", round);
                    task.Parameters.AddWithValue("$title", repair.Title);
                    task.Parameters.AddWithValue("$evidence", repair.Evidence is null ? DBNull.Value : JsonSerializer.Serialize(repair.Evidence, FindingJson));
                    task.Parameters.AddWithValue("$description", repair.Description);
                    task.Parameters.AddWithValue("$criteria", JsonSerializer.Serialize(repair.Criteria, FindingJson));
                    task.Parameters.AddWithValue("$areas", JsonSerializer.Serialize(repair.Areas, FindingJson));
                    task.Parameters.AddWithValue("$now", now);
                    var added = Convert.ToInt32(await task.ExecuteScalarAsync());
                    await WritePanelAssignmentAsync(conn, null, runId, added, repair.PanelAssignment);
                    number ??= added;
                }

                await using var marker = Cmd(conn, """
                    INSERT INTO automatic_final_review_repairs (run_id, round, task_number, decision_id, created_at)
                    VALUES ($run, $round, $task, $decision, $now)
                    """);
                marker.Parameters.AddWithValue("$run", runId);
                marker.Parameters.AddWithValue("$round", round);
                marker.Parameters.AddWithValue("$task", number);
                marker.Parameters.AddWithValue("$decision", decisionId);
                marker.Parameters.AddWithValue("$now", now);
                await marker.ExecuteNonQueryAsync();
                await ExecAsync(conn, "COMMIT");
                return true;
            }
            catch
            {
                await ExecAsync(conn, "ROLLBACK");
                throw;
            }
        });
    }

    public async Task AddReviewDecisionAsync(long runId, ReviewDecision decision)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO review_decisions (run_id, round, action, selected, dismissed, note, created_at, carry_pending_dismissals)
                VALUES ($run, $round, $action, $selected, $dismissed, $note, $now, $carry)
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$round", decision.Round);
            cmd.Parameters.AddWithValue("$action", decision.Action.ToString());
            cmd.Parameters.AddWithValue("$selected", JsonSerializer.Serialize(decision.Selected));
            cmd.Parameters.AddWithValue("$dismissed", JsonSerializer.Serialize(decision.Dismissed));
            cmd.Parameters.AddWithValue("$note", (object?)decision.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$carry", (object?)decision.CarryDismissalsIntoPendingRound ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", Now());
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }
            return 0;
        });
    }

    public Task RecordEmptyLegacyReviewRoundAsync(long runId, int round) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, """
            INSERT INTO legacy_review_round_evidence (run_id, round, completed) VALUES ($run, $round, 1)
            ON CONFLICT (run_id, round) DO UPDATE SET completed = excluded.completed
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$round", round);
        return await cmd.ExecuteNonQueryAsync();
    });

    public async Task<IReadOnlyList<LegacyReviewRoundEvidence>> ListLegacyReviewRoundEvidenceAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT round, completed FROM legacy_review_round_evidence WHERE run_id = $run ORDER BY round");
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rounds = new List<LegacyReviewRoundEvidence>();
        while (await reader.ReadAsync()) rounds.Add(new(reader.GetInt32(0), reader.GetBoolean(1)));
        return rounds;
    }

    public async Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT round, action, selected, dismissed, note, created_at, carry_pending_dismissals FROM review_decisions WHERE run_id = $run ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<ReviewDecision>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new ReviewDecision(r.GetInt32(0), Enum.Parse<ReviewAction>(r.GetString(1)),
                JsonSerializer.Deserialize<string[]>(r.GetString(2))!, JsonSerializer.Deserialize<string[]>(r.GetString(3))!,
                Text(r, 4), ParseTime(r.GetString(5)))
            {
                CarryDismissalsIntoPendingRound = r.IsDBNull(6) ? null : r.GetBoolean(6),
            });
        return list;
    }

    public async Task AddReplanAsync(long runId, Replan replan)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO replans (run_id, plan, failed_task, execution_id, solvable, reason, met, created_at, limits_json)
                VALUES ($run, $plan, $failed, $execution, $solvable, $reason, $met, $now, $limits)
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$plan", replan.Plan);
            cmd.Parameters.AddWithValue("$failed", replan.FailedTask);
            cmd.Parameters.AddWithValue("$execution", replan.ExecutionId);
            cmd.Parameters.AddWithValue("$solvable", replan.Solvable ? 1 : 0);
            cmd.Parameters.AddWithValue("$reason", replan.Reason);
            cmd.Parameters.AddWithValue("$met", JsonSerializer.Serialize(replan.Met, FindingJson));
            cmd.Parameters.AddWithValue("$limits", replan.Limits is null ? DBNull.Value : JsonSerializer.Serialize(replan.Limits, FindingJson));
            cmd.Parameters.AddWithValue("$now", Now());
            try { await cmd.ExecuteNonQueryAsync(); }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                throw new KeyNotFoundException($"Run {runId} not found.", e);
            }
            return 0;
        });
    }

    public async Task<IReadOnlyList<Replan>> ListReplansAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            """
            SELECT plan, failed_task, execution_id, solvable, reason, met, created_at, limits_json FROM replans
            WHERE run_id = $run ORDER BY rowid
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<Replan>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new Replan(r.GetInt32(0), r.GetInt32(1), r.GetInt64(2), r.GetInt64(3) != 0, r.GetString(4),
                JsonSerializer.Deserialize<string[]>(r.GetString(5), FindingJson)!, ParseTime(r.GetString(6)),
                r.IsDBNull(7) ? null : JsonSerializer.Deserialize<ReplanLimits>(r.GetString(7), FindingJson)));
        return list;
    }

    public async Task<AgentExecution> FinishExecutionAsync(
        long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error,
        ExecutionUsage? usage = null)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                UPDATE executions SET state = $state, finished_at = $now,
                    input_tokens = $in, output_tokens = $out, error = $error,
                    cache_creation_tokens = $cc, cache_read_tokens = $cr, cost_usd = $cost, turns = $turns,
                    api_duration_ms = $api
                WHERE id = $id AND (NOT EXISTS (SELECT 1 FROM final_verification_invocations i WHERE i.execution_id = executions.id)
                    OR (state = 'Running' AND finished_at IS NULL))
                """);
            cmd.Parameters.AddWithValue("$cc", (object?)usage?.CacheCreationTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cr", (object?)usage?.CacheReadTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cost", usage?.CostUsd is { } cost ? (object)(double)cost : DBNull.Value);
            cmd.Parameters.AddWithValue("$turns", (object?)usage?.Turns ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$api", (object?)usage?.ApiDurationMs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$in", inputTokens);
            cmd.Parameters.AddWithValue("$out", outputTokens);
            cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", executionId);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Execution {executionId} not found.");
            return (await GetExecutionAsync(conn, executionId))!;
        });
    }

    public async Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text)
    {
        return await WriteAsync(async conn =>
        {
            var at = Now();
            await using var cmd = Cmd(conn,
                """
                INSERT INTO output_events (execution_id, seq, at, kind, text)
                VALUES ($exec, (SELECT COALESCE(MAX(seq), 0) + 1 FROM output_events WHERE execution_id = $exec),
                        $at, $kind, $text)
                RETURNING seq
                """);
            cmd.Parameters.AddWithValue("$exec", executionId);
            cmd.Parameters.AddWithValue("$at", at);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$text", text);
            var seq = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return new OutputEvent(executionId, seq, ParseTime(at), kind, text);
        });
    }

    public async Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {ExecutionColumns} FROM executions WHERE run_id = $run ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<AgentExecution>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadExecution(r));
        return list;
    }

    public async Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT execution_id, seq, at, kind, text FROM output_events WHERE execution_id = $exec ORDER BY seq");
        cmd.Parameters.AddWithValue("$exec", executionId);
        var list = new List<OutputEvent>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new OutputEvent(r.GetInt64(0), r.GetInt32(1), ParseTime(r.GetString(2)), r.GetString(3), r.GetString(4)));
        return list;
    }

    public async Task<int> FailInterruptedRunsAsync(string reason)
    {
        return await WriteAsync(async conn =>
        {
            var now = Now();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            await using (var execs = Cmd(conn,
                """
                UPDATE executions SET state = 'Failed', finished_at = $now, error = $reason
                WHERE state = 'Running' AND run_id IN (SELECT id FROM runs WHERE state = 'Running')
                """))
            {
                execs.Transaction = tx;
                execs.Parameters.AddWithValue("$now", now);
                execs.Parameters.AddWithValue("$reason", reason);
                await execs.ExecuteNonQueryAsync();
            }

            await using (var tasks = Cmd(conn,
                """
                UPDATE tasks SET state = 'Stopped', finished_at = $now
                WHERE state = 'Running' AND run_id IN (SELECT id FROM runs WHERE state = 'Running')
                """))
            {
                tasks.Transaction = tx;
                tasks.Parameters.AddWithValue("$now", now);
                await tasks.ExecuteNonQueryAsync();
            }

            int count;
            await using (var runs = Cmd(conn,
                "UPDATE runs SET state = 'Failed', failure_reason = $reason, finished_at = $now WHERE state = 'Running'"))
            {
                runs.Transaction = tx;
                runs.Parameters.AddWithValue("$now", now);
                runs.Parameters.AddWithValue("$reason", reason);
                count = await runs.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return count;
        });
    }

    public async Task<BenchRun> CreateBenchAsync(string? label, int k, string configJson, IReadOnlyList<BenchRunSpec> runs)
    {
        return await WriteAsync(async conn =>
        {
            var now = Now();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();
            long benchId;
            await using (var cmd = Cmd(conn,
                "INSERT INTO bench_runs (label, k, config_json, created_at) VALUES ($label, $k, $config, $now) RETURNING id"))
            {
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$label", (object?)label ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$k", k);
                cmd.Parameters.AddWithValue("$config", configJson);
                cmd.Parameters.AddWithValue("$now", now);
                benchId = (long)(await cmd.ExecuteScalarAsync())!;
            }

            foreach (var spec in runs)
            {
                long runId;
                await using (var cmd = Cmd(conn,
                    """
                    INSERT INTO runs (source, title, snapshot_text, snapshot_sha256, state, created_at, repo, repo_path,
                                      metrics_recorded, base_commit, bench_id, agent_backend, hosting_provider, github_repository)
                    VALUES ($source, $title, $text, $sha, 'Queued', $now, $repo, $repoPath, 1, $base, $bench, $backend, $hosting, $github)
                    RETURNING id
                    """))
                {
                    cmd.Transaction = tx;
                    cmd.Parameters.AddWithValue("$source", $"bench:{spec.CaseName}#{spec.Iteration}");
                    cmd.Parameters.AddWithValue("$title", spec.Title);
                    cmd.Parameters.AddWithValue("$text", spec.Snapshot.Text);
                    cmd.Parameters.AddWithValue("$sha", spec.Snapshot.Sha256);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.Parameters.AddWithValue("$repo", spec.Repo);
                    cmd.Parameters.AddWithValue("$repoPath", spec.RepoPath);
                    cmd.Parameters.AddWithValue("$base", spec.BaseCommit);
                    cmd.Parameters.AddWithValue("$bench", benchId);
                    cmd.Parameters.AddWithValue("$backend", spec.AgentBackend);
                    cmd.Parameters.AddWithValue("$hosting", spec.HostingProvider);
                    cmd.Parameters.AddWithValue("$github", (object?)spec.GitHubRepository ?? DBNull.Value);
                    runId = (long)(await cmd.ExecuteScalarAsync())!;
                }

                if (spec.FinalVerification is not null)
                    await InsertEnrollmentAsync(conn, tx, runId, EnrollmentJson(spec.FinalVerification, spec.Repo, spec.RepoPath));

                await using var item = Cmd(conn,
                    "INSERT INTO bench_items (bench_id, case_name, iteration, run_id) VALUES ($bench, $case, $iter, $run)");
                item.Transaction = tx;
                item.Parameters.AddWithValue("$bench", benchId);
                item.Parameters.AddWithValue("$case", spec.CaseName);
                item.Parameters.AddWithValue("$iter", spec.Iteration);
                item.Parameters.AddWithValue("$run", runId);
                await item.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return (await GetBenchAsync(conn, benchId))!;
        });
    }

    public async Task<BenchRun?> GetBenchAsync(long id)
    {
        await using var conn = await OpenAsync();
        return await GetBenchAsync(conn, id);
    }

    private static async Task<BenchRun?> GetBenchAsync(SqliteConnection conn, long id)
    {
        await using var cmd = Cmd(conn,
            "SELECT id, label, k, config_json, created_at, finished_at FROM bench_runs WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadBench(r) : null;
    }

    public async Task<IReadOnlyList<BenchRun>> ListBenchesAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT id, label, k, config_json, created_at, finished_at FROM bench_runs ORDER BY id");
        var list = new List<BenchRun>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadBench(r));
        return list;
    }

    private static BenchRun ReadBench(SqliteDataReader r) => new(
        r.GetInt64(0), Text(r, 1), r.GetInt32(2), r.GetString(3), ParseTime(r.GetString(4)),
        r.IsDBNull(5) ? null : ParseTime(r.GetString(5)));

    public async Task<IReadOnlyList<BenchItem>> ListBenchItemsAsync(long benchId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            """
            SELECT bench_id, case_name, iteration, run_id, result, grade_json FROM bench_items
            WHERE bench_id = $bench ORDER BY case_name, iteration
            """);
        cmd.Parameters.AddWithValue("$bench", benchId);
        var list = new List<BenchItem>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new BenchItem(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetInt64(3), Text(r, 4), Text(r, 5)));
        return list;
    }

    public async Task SetBenchItemResultAsync(long benchId, string caseName, int iteration, string result, string? gradeJson)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                UPDATE bench_items SET result = $result, grade_json = $grade
                WHERE bench_id = $bench AND case_name = $case AND iteration = $iter
                """);
            cmd.Parameters.AddWithValue("$result", result);
            cmd.Parameters.AddWithValue("$grade", (object?)gradeJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bench", benchId);
            cmd.Parameters.AddWithValue("$case", caseName);
            cmd.Parameters.AddWithValue("$iter", iteration);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Benchmark {benchId} has no item {caseName}#{iteration}.");
            return 0;
        });
    }

    public async Task SetBenchFinishedAsync(long benchId)
    {
        await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn, "UPDATE bench_runs SET finished_at = $now WHERE id = $id AND finished_at IS NULL");
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$id", benchId);
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, Task<T>> work)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = await OpenAsync();
            return await work(conn);
        }
        finally { _writeLock.Release(); }
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync();
            await ExecAsync(conn, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000");
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = Cmd(conn, sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqliteCommand Cmd(SqliteConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private static async Task<Run?> GetRunAsync(SqliteConnection conn, long id)
    {
        await using var cmd = Cmd(conn, $"SELECT {RunColumns} FROM runs WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadRun(r) : null;
    }

    private static async Task<AgentExecution?> GetExecutionAsync(SqliteConnection conn, long id)
    {
        await using var cmd = Cmd(conn, $"SELECT {ExecutionColumns} FROM executions WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadExecution(r) : null;
    }

    private static async Task<IReadOnlyList<PlanTask>> ListTasksAsync(SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, $"SELECT {TaskColumns} FROM tasks WHERE run_id = $run ORDER BY number");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<PlanTask>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadTask(r));
        return list;
    }

    private static async Task<PlanTask?> GetTaskAsync(SqliteConnection conn, long runId, int number)
    {
        await using var cmd = Cmd(conn, $"SELECT {TaskColumns} FROM tasks WHERE run_id = $run AND number = $number");
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$number", number);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadTask(r) : null;
    }

    private static PlanTask ReadTask(SqliteDataReader r) => new(
        r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3),
        JsonSerializer.Deserialize<string[]>(r.GetString(4), FindingJson)!,
        JsonSerializer.Deserialize<string[]>(r.GetString(5), FindingJson)!,
        Enum.Parse<TaskState>(r.GetString(6)),
        Text(r, 7),
        r.IsDBNull(8) ? null : JsonSerializer.Deserialize<string[]>(r.GetString(8), FindingJson),
        r.IsDBNull(9) ? null : r.GetInt32(9),
        Text(r, 10),
        r.IsDBNull(11) ? null : r.GetInt32(11),
        r.IsDBNull(12) ? null : r.GetInt32(12),
        Text(r, 13), Text(r, 14),
        r.IsDBNull(15) ? null : JsonSerializer.Deserialize<TaskEvidence>(r.GetString(15), FindingJson),
        r.IsDBNull(16) ? null : JsonSerializer.Deserialize<AssignedBlocker[]>(r.GetString(16), FindingJson));

    private static Run ReadRun(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2),
        new PbiSnapshot(r.GetString(3), r.GetString(4)),
        Enum.Parse<RunState>(r.GetString(5)),
        r.IsDBNull(6) ? null : r.GetString(6),
        ParseTime(r.GetString(7)),
        r.IsDBNull(8) ? null : ParseTime(r.GetString(8)),
        r.IsDBNull(9) ? null : ParseTime(r.GetString(9)),
        Text(r, 10), Text(r, 11), Text(r, 12), Text(r, 13), Text(r, 14),
        r.IsDBNull(15) ? null : JsonSerializer.Deserialize<string[]>(r.GetString(15)),
        r.IsDBNull(16) ? null : r.GetInt64(16),
        r.IsDBNull(17) ? null : r.GetInt64(17), Text(r, 18),
        r.IsDBNull(19) ? null : ParseTime(r.GetString(19)),
        r.GetInt64(20) != 0,
        Text(r, 21),
        r.IsDBNull(22) ? null : r.GetInt64(22), r.GetString(23), r.GetString(24), Text(r, 25), r.GetBoolean(26), r.GetBoolean(27));

    private static string? Text(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    private static AgentExecution ReadExecution(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
        Enum.Parse<ExecutionState>(r.GetString(5)),
        ParseTime(r.GetString(6)),
        r.IsDBNull(7) ? null : ParseTime(r.GetString(7)),
        r.GetInt32(8), r.GetInt32(9),
        r.IsDBNull(10) ? null : r.GetString(10),
        r.GetInt32(11),
        r.IsDBNull(12) ? null : r.GetInt32(12),
        r.IsDBNull(13) ? null : r.GetInt32(13),
        r.IsDBNull(14) ? null : r.GetInt32(14),
        r.IsDBNull(15) ? null : (decimal)r.GetDouble(15),
        r.IsDBNull(16) ? null : r.GetInt32(16),
        r.IsDBNull(17) ? null : r.GetInt64(17), Text(r, 18), Text(r, 19));

    private string Now() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
