using System.Text.Json;
using CFactory.Core;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public async Task<bool> HasVerdictAuditAsync(long runId, int? taskNumber, int attempt)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT 1 FROM verdict_audits WHERE run_id=$run AND task_number=$task AND attempt=$attempt
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", taskNumber ?? 0);
        cmd.Parameters.AddWithValue("$attempt", attempt);
        return await cmd.ExecuteScalarAsync() is not null;
    }

    public Task<bool> TryRecordVerdictAsync(long runId, VerdictAudit audit) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, """
            INSERT INTO verdict_audits(run_id, task_number, attempt, review_execution, pending, payload)
            VALUES ($run, $task, $attempt, $review, $pending, $payload)
            ON CONFLICT(run_id, task_number, attempt) DO NOTHING
            """);
        cmd.Parameters.AddWithValue("$pending", audit.Status == "pending" ? 1 : 0);
        BindAudit(cmd, runId, audit);
        return await cmd.ExecuteNonQueryAsync() == 1;
    });

    // Bind before the runner is called. Stop, cancellation and a host crash may never return a reply.
    public Task BindCorrectionAsync(AgentExecution execution) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, """
            UPDATE verdict_audits SET payload=json_set(payload, '$.CorrectionExecutionId', $id)
            WHERE run_id=$run AND task_number=$task AND attempt=$attempt AND pending=1
              AND json_extract(payload, '$.CorrectionExecutionId') IS NULL
            """);
        cmd.Parameters.AddWithValue("$run", execution.RunId);
        cmd.Parameters.AddWithValue("$task", execution.Task ?? 0);
        cmd.Parameters.AddWithValue("$attempt", execution.Attempt);
        cmd.Parameters.AddWithValue("$id", execution.Id);
        if (await cmd.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("Review correction is not reserved or was already dispatched.");
        return true;
    });

    public Task CompleteCorrectionAsync(long runId, VerdictAudit audit) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, """
            UPDATE verdict_audits SET pending=0, payload=$payload
            WHERE run_id=$run AND task_number=$task AND attempt=$attempt AND review_execution=$review AND pending=1
            """);
        BindAudit(cmd, runId, audit);
        if (await cmd.ExecuteNonQueryAsync() != 1)
            throw new InvalidOperationException("No matching pending review correction.");
        return true;
    });

    private static void BindAudit(Microsoft.Data.Sqlite.SqliteCommand cmd, long runId, VerdictAudit audit)
    {
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", audit.TaskNumber ?? 0);
        cmd.Parameters.AddWithValue("$attempt", audit.Attempt);
        cmd.Parameters.AddWithValue("$review", audit.ReviewExecutionId);
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(audit));
    }

    public async Task<IReadOnlyList<VerdictAudit>> ListVerdictAuditsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT payload FROM verdict_audits WHERE run_id=$run ORDER BY review_execution");
        cmd.Parameters.AddWithValue("$run", runId);
        await using var rows = await cmd.ExecuteReaderAsync();
        var audits = new List<VerdictAudit>();
        while (await rows.ReadAsync())
            audits.Add(JsonSerializer.Deserialize<VerdictAudit>(rows.GetString(0))
                ?? throw new InvalidDataException("Invalid review verdict audit."));
        return audits;
    }
}
