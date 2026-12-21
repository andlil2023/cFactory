using System.Text.Json;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public Task<Run> CompleteTaskRecoveryAsync(TaskRecoveryClaim claim, TaskRecoveryMode mode, string? note, string? model = null) => WriteAsync(async conn =>
    {
        if (!Enum.IsDefined(mode)) throw new InvalidOperationException("Unknown recovery mode.");
        if (model is not null && mode != TaskRecoveryMode.Resume) throw new InvalidOperationException("Model override requires resume.");
        await using var tx = conn.BeginTransaction(); // IMMEDIATE: claim/source checks and every write share ownership.
        await using var owner = Cmd(conn, """
            SELECT COUNT(*) FROM task_recovery_claims c
            JOIN runs r ON r.id=c.run_id
            JOIN tasks t ON t.run_id=c.run_id AND t.number=c.task_number AND t.plan=c.plan
            JOIN executions e ON e.id=c.execution_id AND e.run_id=c.run_id AND e.task=c.task_number
            WHERE c.run_id=$run AND c.plan=$plan AND c.task_number=$task AND c.execution_id=$execution AND c.owner=$owner
              AND r.state IN ('Failed','NeedsClarification') AND t.state='Failed' AND e.state='Failed' AND e.stage='implement'
              AND c.plan=(SELECT MAX(plan) FROM tasks WHERE run_id=c.run_id)
              AND c.execution_id=(SELECT MAX(id) FROM executions WHERE run_id=c.run_id AND task=c.task_number AND stage='implement')
            """);
        owner.Transaction = tx;
        owner.Parameters.AddWithValue("$run", claim.RunId);
        owner.Parameters.AddWithValue("$plan", claim.Plan);
        owner.Parameters.AddWithValue("$task", claim.TaskNumber);
        owner.Parameters.AddWithValue("$execution", claim.ExecutionId);
        owner.Parameters.AddWithValue("$owner", claim.Owner);
        if ((long)(await owner.ExecuteScalarAsync())! != 1) throw new InvalidOperationException("Recovery source is stale or already handled, or claim ownership does not match.");
        var run = (await GetRunAsync(conn, claim.RunId))!;
        if (run.State == RunState.NeedsClarification && (mode != TaskRecoveryMode.Resume || string.IsNullOrWhiteSpace(note)))
            throw new InvalidOperationException("Task clarification requires resume with a nonempty note.");
        var latest = (await ListTasksAsync(conn, claim.RunId)).Where(t => t.Plan == claim.Plan).OrderBy(t => t.Number).ToList();
        if (latest.FirstOrDefault(t => t.State is not (TaskState.Done or TaskState.Replaced))?.Number != claim.TaskNumber)
            throw new InvalidOperationException("Recovery source is not the first unfinished task.");
        TaskCheckpoint? checkpoint = null;
        if (mode is TaskRecoveryMode.Resume or TaskRecoveryMode.Handoff)
        {
            await using var saved = Cmd(conn, "SELECT workspace_json, failure_kind, diagnostic FROM task_checkpoints WHERE run_id=$run AND plan=$plan AND task_number=$task AND execution_id=$execution");
            saved.Transaction = tx;
            saved.Parameters.AddWithValue("$run", claim.RunId);
            saved.Parameters.AddWithValue("$plan", claim.Plan);
            saved.Parameters.AddWithValue("$task", claim.TaskNumber);
            saved.Parameters.AddWithValue("$execution", claim.ExecutionId);
            await using var reader = await saved.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) throw new InvalidOperationException("The failed attempt has no recorded checkpoint.");
            checkpoint = new TaskCheckpoint(claim.RunId, claim.Plan, claim.TaskNumber, claim.ExecutionId,
                JsonSerializer.Deserialize<WorkspaceCheckpoint>(reader.GetString(0))!, reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
            if ((mode == TaskRecoveryMode.Handoff) != (checkpoint.FailureKind == TaskCheckpoint.HandoffKind))
                throw new InvalidOperationException("The selected recovery mode does not match the saved checkpoint.");
        }
        var (numbers, drafts) = await TaskRecoveryPlan.ReplacementsAsync(latest, run, note,
            await ListReviewsAsync(conn, claim.RunId), number => ReadPanelAssignmentAsync(conn, tx, claim.RunId, number));
        var replacements = await WriteTaskRowsAsync(conn, tx, claim.RunId, claim.Plan, drafts, true, numbers, false);
        if (checkpoint is not null)
        {
            await using var handoff = Cmd(conn, "INSERT INTO task_recovery_handoffs(run_id, task_number, handoff_json) VALUES($run,$task,$json)");
            handoff.Transaction = tx;
            handoff.Parameters.AddWithValue("$run", claim.RunId);
            handoff.Parameters.AddWithValue("$task", replacements[0]);
            handoff.Parameters.AddWithValue("$json", JsonSerializer.Serialize(new TaskRecoveryHandoff(checkpoint, note, model)));
            await handoff.ExecuteNonQueryAsync();
            if (mode == TaskRecoveryMode.Handoff)
            {
                await using var selection = Cmd(conn, """
                    INSERT INTO handoff_recovery_selections(run_id, task_number, source_execution_id)
                    VALUES ($run, $task, $execution)
                    """);
                selection.Transaction = tx;
                selection.Parameters.AddWithValue("$run", claim.RunId);
                selection.Parameters.AddWithValue("$task", replacements[0]);
                selection.Parameters.AddWithValue("$execution", claim.ExecutionId);
                await selection.ExecuteNonQueryAsync();
            }
        }
        await using var retry = Cmd(conn, """
            INSERT INTO executions(run_id, stage, role, model, state, started_at, finished_at, input_tokens, output_tokens, attempt, agent_backend)
            VALUES($run,'retry','factory','','Succeeded',$now,$now,0,0,1,$backend) RETURNING id
            """);
        retry.Transaction = tx;
        retry.Parameters.AddWithValue("$run", claim.RunId);
        retry.Parameters.AddWithValue("$now", Now());
        retry.Parameters.AddWithValue("$backend", run.AgentBackend);
        var executionId = (long)(await retry.ExecuteScalarAsync())!;
        await using var output = Cmd(conn, "INSERT INTO output_events(execution_id,seq,at,kind,text) VALUES($execution,1,$now,'system',$text)");
        output.Transaction = tx;
        output.Parameters.AddWithValue("$execution", executionId);
        output.Parameters.AddWithValue("$now", Now());
        output.Parameters.AddWithValue("$text", $"retry: {mode.ToString().ToLowerInvariant()} task {claim.TaskNumber} from execution {claim.ExecutionId}" +
            (model is null ? "" : $". Implementation model: {model}") + (string.IsNullOrWhiteSpace(note) ? "" : $". Note: {note}"));
        await output.ExecuteNonQueryAsync();
        await using var finish = Cmd(conn, "UPDATE runs SET state='Queued', failure_reason=NULL, resume_at=NULL, is_held=0 WHERE id=$run; DELETE FROM task_recovery_claims WHERE run_id=$run;");
        finish.Transaction = tx;
        finish.Parameters.AddWithValue("$run", claim.RunId);
        await finish.ExecuteNonQueryAsync();
        await tx.CommitAsync();
        return (await GetRunAsync(conn, claim.RunId))!;
    });

    public async Task<(bool Selected, int? PendingTask)> HandoffRecoveryStateAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT h.handoff_json, s.source_execution_id, t.number, t.state FROM tasks t
            LEFT JOIN task_recovery_handoffs h ON h.run_id=t.run_id AND h.task_number=t.number
            LEFT JOIN handoff_recovery_selections s ON s.run_id=t.run_id AND s.task_number=t.number
            WHERE t.run_id=$run AND t.state <> 'Replaced'
              AND (h.task_number IS NOT NULL OR s.task_number IS NOT NULL)
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var selected = false;
        int? pending = null;
        while (await reader.ReadAsync())
        {
            // Validate both sides before even an investigation can touch this run.
            if (ReadHandoff(reader)?.Checkpoint.FailureKind != TaskCheckpoint.HandoffKind) continue;
            selected = true;
            if (reader.GetString(3) == nameof(TaskState.Done)) continue;
            if (pending is not null) throw new InvalidOperationException("Ambiguous pending handoff recovery.");
            pending = reader.GetInt32(2);
        }
        return (selected, pending);
    }

    public Task<bool> TryReserveHandoffAsync(long runId, int taskNumber, long sourceExecutionId) => WriteAsync(async conn =>
    {
        await using var reserve = Cmd(conn, """
            UPDATE handoff_recovery_selections SET reserved=1
            WHERE run_id=$run AND task_number=$task AND source_execution_id=$source AND reserved=0
              AND EXISTS (SELECT 1 FROM tasks WHERE run_id=$run AND number=$task AND state='Running')
            """);
        reserve.Parameters.AddWithValue("$run", runId);
        reserve.Parameters.AddWithValue("$task", taskNumber);
        reserve.Parameters.AddWithValue("$source", sourceExecutionId);
        return await reserve.ExecuteNonQueryAsync() == 1;
    });

    public async Task<TaskRecoveryHandoff?> GetTaskRecoveryHandoffAsync(long runId, int taskNumber)
    {
        await using var conn = await OpenAsync();
        // A missing or mismatched selection must never silently become an ordinary writer.
        await using var cmd = Cmd(conn, """
            SELECT (SELECT handoff_json FROM task_recovery_handoffs WHERE run_id=$run AND task_number=$task),
                   (SELECT source_execution_id FROM handoff_recovery_selections WHERE run_id=$run AND task_number=$task)
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", taskNumber);
        await using var reader = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();
        return ReadHandoff(reader);
    }

    private static TaskRecoveryHandoff? ReadHandoff(SqliteDataReader reader)
    {
        var handoff = reader.IsDBNull(0) ? null : JsonSerializer.Deserialize<TaskRecoveryHandoff>(reader.GetString(0))
            ?? throw new InvalidOperationException("Recovery handoff is unreadable.");
        long? selected = reader.IsDBNull(1) ? null : reader.GetInt64(1);
        if (selected != (handoff?.Checkpoint.FailureKind == TaskCheckpoint.HandoffKind ? handoff.Checkpoint.ExecutionId : (long?)null))
            throw new InvalidOperationException("Handoff recovery selection is missing or stale.");
        return handoff;
    }
}
