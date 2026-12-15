using System.Text.RegularExpressions;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IGenerationReservationStore
{
    // Test seam: observe an actual busy acquisition before retrying with the normal timeout.
    internal Action? GenerationTransactionContended { get; set; }

    private SqliteTransaction BeginGenerationTransaction(SqliteConnection conn)
    {
        if (GenerationTransactionContended is null) return conn.BeginTransaction();
        var timeout = conn.DefaultTimeout;
        try
        {
            conn.DefaultTimeout = 1;
            return conn.BeginTransaction();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
        {
            GenerationTransactionContended();
        }
        finally { conn.DefaultTimeout = timeout; }
        return conn.BeginTransaction();
    }

    public Task<GenerationReservationResult> ReserveGenerationAsync(GenerationReservationRequest request)
    {
        static GenerationReservationResult Deny(GenerationReservationDenial reason) => new(null, reason);
        if (request is null || request.RunId <= 0 || request.TaskNumber <= 0 || request.Attempt <= 0 || request.ExecutionId <= 0 ||
            string.IsNullOrEmpty(request.PolicyRevision) || string.IsNullOrEmpty(request.ProjectAlias) ||
            request.Method is null || !Regex.IsMatch(request.Method, @"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+\z") ||
            request.Mode is not ("current" or "baseline") || request.TaskParent is null ||
            !Regex.IsMatch(request.TaskParent, @"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z"))
            return Task.FromResult(Deny(GenerationReservationDenial.InvalidRequest));

        // SQLite's immediate transaction acquisition can block while another store writes.
        // Keep that wait off callers' synchronization contexts.
        return Task.Run(() => WriteAsync(async conn =>
        {
            await using var tx = BeginGenerationTransaction(conn);
            await using (var cmd = Cmd(conn, "SELECT COUNT(*) FROM executions WHERE id=$execution AND run_id=$run AND task=$task AND attempt=$attempt AND stage='implement' AND role='implement' AND state='Running' AND finished_at IS NULL"))
            {
                cmd.Transaction = tx;
                cmd.Parameters.AddWithValue("$execution", request.ExecutionId);
                cmd.Parameters.AddWithValue("$run", request.RunId);
                cmd.Parameters.AddWithValue("$task", request.TaskNumber);
                cmd.Parameters.AddWithValue("$attempt", request.Attempt);
                if ((long)(await cmd.ExecuteScalarAsync())! != 1) return Deny(GenerationReservationDenial.Ineligible);
            }
            var capture = await ReadArtifactPolicyAsync(conn, request.RunId, tx);
            if (capture is null || capture.Policy.Revision != request.PolicyRevision)
                return Deny(GenerationReservationDenial.Ineligible);
            var settings = capture.Policy.Settings;
            if (!settings.Enabled || settings.Projects is null || !settings.Projects.Keys.Any(k => string.Equals(k, request.ProjectAlias, StringComparison.Ordinal)))
                return Deny(GenerationReservationDenial.Ineligible);
            await using (var count = Cmd(conn, "SELECT COUNT(*) FROM generation_reservations WHERE run_id=$run AND task_number=$task AND attempt=$attempt"))
            {
                count.Transaction = tx;
                count.Parameters.AddWithValue("$run", request.RunId);
                count.Parameters.AddWithValue("$task", request.TaskNumber);
                count.Parameters.AddWithValue("$attempt", request.Attempt);
                if ((long)(await count.ExecuteScalarAsync())! >= settings.MaxCallsPerAttempt) return Deny(GenerationReservationDenial.BudgetExhausted);
            }
            var id = Guid.NewGuid().ToString("N");
            await using (var insert = Cmd(conn, """
                INSERT INTO generation_reservations(generation_id,run_id,task_number,attempt,execution_id,policy_revision,project_alias,method,mode,task_parent,started_at)
                VALUES($id,$run,$task,$attempt,$execution,$revision,$alias,$method,$mode,$parent,$started)
                """))
            {
                insert.Transaction = tx;
                insert.Parameters.AddWithValue("$id", id);
                insert.Parameters.AddWithValue("$run", request.RunId);
                insert.Parameters.AddWithValue("$task", request.TaskNumber);
                insert.Parameters.AddWithValue("$attempt", request.Attempt);
                insert.Parameters.AddWithValue("$execution", request.ExecutionId);
                insert.Parameters.AddWithValue("$revision", request.PolicyRevision);
                insert.Parameters.AddWithValue("$alias", request.ProjectAlias);
                insert.Parameters.AddWithValue("$method", request.Method);
                insert.Parameters.AddWithValue("$mode", request.Mode);
                insert.Parameters.AddWithValue("$parent", request.TaskParent);
                insert.Parameters.AddWithValue("$started", Now());
                await insert.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            return new GenerationReservationResult(id, null);
        }));
    }
}
