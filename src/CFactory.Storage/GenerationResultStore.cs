using System.Text.RegularExpressions;
using CFactory.Core;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IGenerationResultStore
{
    public Task<IReadOnlyList<GenerationHistoryRecord>> GetGenerationHistoryAsync(long runId) => Task.Run(async () =>
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT r.id,r.generation_id,r.run_id,r.task_number,r.attempt,r.execution_id,
                   r.policy_revision,r.project_alias,r.method,r.mode,r.task_parent,r.started_at,r.finished_at,
                   t.outcome,t.diagnostic,t.input_fingerprint,t.input_hash,t.method_evidence,t.manifest_hash
            FROM generation_reservations r LEFT JOIN generation_results t ON t.generation_id=r.generation_id
            WHERE r.run_id=$run ORDER BY r.id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var records = new List<GenerationHistoryRecord>();
        while (await reader.ReadAsync())
        {
            var result = reader.IsDBNull(13) ? null : new GenerationHistoryResult(
                Enum.Parse<GenerationOutcome>(reader.GetString(13)), reader.GetString(14), reader.GetString(15),
                reader.GetString(16), Enum.Parse<GenerationMethodEvidence>(reader.GetString(17)),
                reader.IsDBNull(18) ? null : reader.GetString(18));
            records.Add(new GenerationHistoryRecord(reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2),
                reader.GetInt32(3), reader.GetInt32(4), reader.GetInt64(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetString(10), DateTimeOffset.Parse(reader.GetString(11)),
                reader.IsDBNull(12) ? null : DateTimeOffset.Parse(reader.GetString(12)), result));
        }
        return (IReadOnlyList<GenerationHistoryRecord>)records;
    });

    public Task<bool> CompleteGenerationAsync(GenerationCompletion completion)
    {
        static bool Digest(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
        if (completion is null || completion.GenerationId is null ||
            !Regex.IsMatch(completion.GenerationId, @"\A[0-9a-f]{32}\z") ||
            !Enum.IsDefined(completion.Outcome) || !Enum.IsDefined(completion.MethodEvidence) ||
            !Digest(completion.InputFingerprint) || !Digest(completion.InputHash) ||
            (completion.ManifestHash is not null && !Digest(completion.ManifestHash)))
            throw new ArgumentException("Invalid terminal metadata", nameof(completion));
        var diagnostic = (completion.Outcome, completion.Diagnostic) switch
        {
            (_, GenerationDiagnostic.None) => "No diagnostic.",
            (GenerationOutcome.Failed, GenerationDiagnostic.GenerationFailed) => "Generation failed.",
            (GenerationOutcome.Canceled, GenerationDiagnostic.Canceled) => "Generation canceled.",
            (GenerationOutcome.Sealed, GenerationDiagnostic.Sealed) => "Generation sealed.",
            _ => throw new ArgumentException("Invalid diagnostic for outcome", nameof(completion))
        };
        return Task.Run(() => WriteAsync(async conn =>
        {
            await using var tx = BeginGenerationTransaction(conn);
            await using (var update = Cmd(conn, "UPDATE generation_reservations SET finished_at=$finished WHERE generation_id=$id AND finished_at IS NULL"))
            {
                update.Transaction = tx;
                update.Parameters.AddWithValue("$finished", Now());
                update.Parameters.AddWithValue("$id", completion.GenerationId);
                if (await update.ExecuteNonQueryAsync() != 1) return false;
            }
            await using (var insert = Cmd(conn, "INSERT INTO generation_results(generation_id,outcome,diagnostic,input_fingerprint,input_hash,method_evidence,manifest_hash) VALUES($id,$outcome,$diagnostic,$fingerprint,$hash,$method,$manifest)"))
            {
                insert.Transaction = tx;
                insert.Parameters.AddWithValue("$id", completion.GenerationId);
                insert.Parameters.AddWithValue("$outcome", completion.Outcome.ToString());
                insert.Parameters.AddWithValue("$diagnostic", diagnostic);
                insert.Parameters.AddWithValue("$fingerprint", completion.InputFingerprint);
                insert.Parameters.AddWithValue("$hash", completion.InputHash);
                insert.Parameters.AddWithValue("$method", completion.MethodEvidence.ToString());
                insert.Parameters.AddWithValue("$manifest", (object?)completion.ManifestHash ?? DBNull.Value);
                await insert.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
            return true;
        }));
    }
}
