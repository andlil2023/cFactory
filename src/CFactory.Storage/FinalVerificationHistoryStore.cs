using System.Text.Json;
using CFactory.Core;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public Task<long> StartFinalVerificationAsync(long runId, string candidateSha, long executionId, long? retryOf = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(candidateSha);
        return WriteAsync(async conn =>
        {
            using var tx = conn.BeginTransaction();
            await using var cmd = Cmd(conn, """
                INSERT INTO final_verification_invocations(run_id,candidate_sha,execution_id)
                SELECT $run,$sha,$execution WHERE EXISTS (SELECT 1 FROM final_verification_enrollments WHERE run_id=$run)
                AND EXISTS (SELECT 1 FROM executions WHERE id=$execution AND run_id=$run AND role='factory' AND task IS NULL AND stage='final-verification' AND state='Running' AND finished_at IS NULL);
                SELECT changes(), last_insert_rowid();
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$sha", candidateSha);
            cmd.Parameters.AddWithValue("$execution", executionId);
            await using var reader = await cmd.ExecuteReaderAsync();
            await reader.ReadAsync();
            if (reader.GetInt64(0) != 1) throw new InvalidOperationException("Final verification requires an enrolled run and its run-level factory execution.");
            var id = reader.GetInt64(1);
            await reader.CloseAsync();
            if (retryOf is { } failed)
            {
                // Both rows commit before the first command. A competing claim or stale source rolls
                // back the invocation (and its task-boundary trigger), never an unbudgeted launch.
                await using var reserve = Cmd(conn, """
                    INSERT INTO final_verification_retries(run_id,candidate_sha,failed_invocation,retry_invocation)
                    SELECT i.run_id,i.candidate_sha,i.id,$id FROM final_verification_invocations i
                    JOIN runs r ON r.id=i.run_id AND r.commit_sha=i.candidate_sha AND r.state='Running'
                    JOIN executions e ON e.id=i.execution_id AND e.state='Failed'
                    WHERE i.id=$failed AND i.run_id=$run AND i.candidate_sha=$sha AND i.completed=0
                      AND i.id=(SELECT MAX(id) FROM final_verification_invocations WHERE run_id=$run AND id<$id)
                      AND EXISTS (SELECT 1 FROM final_verification_outcomes WHERE invocation_id=i.id
                                  AND outcome='Failed' AND exit_code<>0)
                    ON CONFLICT DO NOTHING
                    """);
                reserve.Transaction = tx;
                reserve.Parameters.AddWithValue("$run", runId);
                reserve.Parameters.AddWithValue("$sha", candidateSha);
                reserve.Parameters.AddWithValue("$id", id);
                reserve.Parameters.AddWithValue("$failed", failed);
                if (await reserve.ExecuteNonQueryAsync() != 1)
                    throw new InvalidOperationException("Final verification retry is stale or already used for this candidate.");
            }
            tx.Commit();
            return id;
        });
    }

    public Task AddFinalVerificationOutcomeAsync(long invocationId, FinalVerificationCommandOutcome outcome,
        FinalCommandEvidence? evidence = null, FinalConsoleSpan? console = null) => WriteAsync(async conn =>
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Position < 0 || outcome.Duration < TimeSpan.Zero || !Enum.IsDefined(outcome.Outcome)) throw new ArgumentException("Invalid outcome.", nameof(outcome));
        if (evidence is not null && (outcome.Outcome != FinalVerificationOutcome.Failed || outcome.ExitCode is null or 0
            || evidence.Diagnostic is null || evidence.FailedTests is null || evidence.FailedTests.Any(t => t is null)
            || evidence.Diagnostic.Count > FinalCommandEvidence.MaxLines || evidence.Diagnostic.Any(l => !ValidDiagnosticLine(l))))
            throw new ArgumentException("Expected bounded evidence from a failed command.", nameof(evidence));
        if (console is not null && (outcome.Outcome != FinalVerificationOutcome.Failed || outcome.ExitCode is null or 0 ||
            (console.Count == 0 ? console.FirstSeq != 0 || console.LastSeq != 0 :
             console.Count < 0 || console.FirstSeq <= 0 || console.LastSeq - (long)console.FirstSeq + 1 < console.Count)))
            throw new ArgumentException("Invalid failed command console span.", nameof(console));
        using var tx = conn.BeginTransaction();
        await using var cmd = Cmd(conn, """
            INSERT INTO final_verification_outcomes(invocation_id,position,name,outcome,exit_code,duration_ticks)
            SELECT $id,$position,$name,$outcome,$exit,$duration WHERE EXISTS
              (SELECT 1 FROM final_verification_invocations i JOIN executions e ON e.id=i.execution_id WHERE i.id=$id AND i.completed=0 AND e.state='Running' AND e.finished_at IS NULL);
            """);
        cmd.Parameters.AddWithValue("$id", invocationId);
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$position", outcome.Position);
        cmd.Parameters.AddWithValue("$name", outcome.Name);
        cmd.Parameters.AddWithValue("$outcome", outcome.Outcome.ToString());
        cmd.Parameters.AddWithValue("$exit", (object?)outcome.ExitCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$duration", outcome.Duration.Ticks);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Invocation is missing or completed.");
        if (evidence is not null)
        {
            await using var write = Cmd(conn, "INSERT INTO final_command_repair_inputs(invocation_id,position,evidence_json) VALUES($id,$pos,$data)");
            write.Transaction = tx;
            write.Parameters.AddWithValue("$id", invocationId);
            write.Parameters.AddWithValue("$pos", outcome.Position);
            write.Parameters.AddWithValue("$data", JsonSerializer.Serialize(evidence));
            await write.ExecuteNonQueryAsync();
        }
        if (console is not null)
        {
            await using var span = Cmd(conn, "INSERT INTO final_command_console_spans(invocation_id,position,first_seq,last_seq,line_count) VALUES($id,$pos,$first,$last,$count)");
            span.Transaction = tx;
            span.Parameters.AddWithValue("$id", invocationId);
            span.Parameters.AddWithValue("$pos", outcome.Position);
            span.Parameters.AddWithValue("$first", console.FirstSeq);
            span.Parameters.AddWithValue("$last", console.LastSeq);
            span.Parameters.AddWithValue("$count", console.Count);
            await span.ExecuteNonQueryAsync();
        }
        tx.Commit();
        return true;
    });

    private static bool ValidDiagnosticLine(string? line) => line is { Length: <= VerifyCommandCheck.MaxLineLength }
        && !line.AsSpan().ContainsAny('\r', '\n');

    public async Task<FinalCommandEvidence?> ReadFinalCommandEvidenceAsync(long invocationId, int position)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT evidence_json FROM final_command_repair_inputs WHERE invocation_id=$id AND position=$pos");
        cmd.Parameters.AddWithValue("$id", invocationId);
        cmd.Parameters.AddWithValue("$pos", position);
        return await cmd.ExecuteScalarAsync() is string json ? JsonSerializer.Deserialize<FinalCommandEvidence>(json) : null;
    }

    public async Task<FinalConsoleSpan?> ReadFinalConsoleSpanAsync(long invocationId, int position)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT first_seq,last_seq,line_count FROM final_command_console_spans WHERE invocation_id=$id AND position=$pos");
        cmd.Parameters.AddWithValue("$id", invocationId);
        cmd.Parameters.AddWithValue("$pos", position);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)) : null;
    }

    public Task CompleteFinalVerificationAsync(long invocationId) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, "UPDATE final_verification_invocations SET completed=1 WHERE id=$id AND completed=0 AND EXISTS (SELECT 1 FROM executions e WHERE e.id=execution_id AND e.state='Running' AND e.finished_at IS NULL)");
        cmd.Parameters.AddWithValue("$id", invocationId);
        if (await cmd.ExecuteNonQueryAsync() != 1) throw new InvalidOperationException("Invocation is missing or completed.");
        return true;
    });

    public async Task<IReadOnlyList<FinalVerificationInvocation>> ListFinalVerificationsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT i.id,i.candidate_sha,i.execution_id,i.completed,r.failed_invocation
            FROM final_verification_invocations i
            LEFT JOIN final_verification_retries r ON r.retry_invocation=i.id
            WHERE i.run_id=$run ORDER BY i.id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        var invocations = new List<FinalVerificationInvocation>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var id = reader.GetInt64(0);
            await using var outcomes = Cmd(conn, "SELECT position,name,outcome,exit_code,duration_ticks FROM final_verification_outcomes WHERE invocation_id=$id ORDER BY position");
            outcomes.Parameters.AddWithValue("$id", id);
            var rows = new List<FinalVerificationCommandOutcome>();
            await using var r = await outcomes.ExecuteReaderAsync();
            while (await r.ReadAsync()) rows.Add(new(r.GetInt32(0), r.GetString(1), Enum.Parse<FinalVerificationOutcome>(r.GetString(2)), r.IsDBNull(3) ? null : r.GetInt32(3), TimeSpan.FromTicks(r.GetInt64(4))));
            invocations.Add(new(id, runId, reader.GetString(1), reader.GetInt64(2), reader.GetInt64(3) == 1, rows)
                { RetryOf = reader.IsDBNull(4) ? null : reader.GetInt64(4) });
        }
        return invocations;
    }

    public async Task<FinalVerificationInvocation?> FindFinalVerificationPassAsync(long runId, string candidateSha)
    {
        var commands = await GetFinalVerificationEnrollmentAsync(runId);
        if (commands is null || commands.Count == 0) return null;
        var invocations = await ListFinalVerificationsAsync(runId);
        await using var conn = await OpenAsync();
        foreach (var invocation in invocations.Reverse())
        {
            if (!invocation.Completed || invocation.CandidateSha != candidateSha || invocation.Outcomes.Count != commands.Count) continue;
            if (invocation.Outcomes.Where((o, i) => o.Position != i || o.Name != commands[i].Name || o.Outcome != FinalVerificationOutcome.Passed || o.ExitCode != 0).Any()) continue;
            // A repair may return to a SHA seen earlier on this run. Only a pass after allocation
            // proves that the original suite actually ran again, including after a store reopen.
            await using var cmd = Cmd(conn, """
                SELECT COUNT(*) FROM executions WHERE id=$id AND run_id=$run AND stage='final-verification'
                  AND role='factory' AND task IS NULL AND state='Succeeded' AND finished_at IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM executions WHERE run_id=$run AND stage='automatic-final-suite-repair' AND role='factory' AND id>$id)
                """);
            cmd.Parameters.AddWithValue("$id", invocation.ExecutionId);
            cmd.Parameters.AddWithValue("$run", runId);
            if ((long)(await cmd.ExecuteScalarAsync())! == 1) return invocation;
        }
        return null;
    }
}
