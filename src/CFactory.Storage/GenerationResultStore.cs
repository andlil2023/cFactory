using System.Text.RegularExpressions;
using CFactory.Core;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IGenerationResultStore
{
    public Task<bool> CompleteGenerationAsync(GenerationCompletion completion)
    {
        static bool Digest(string? value) => value is not null && Regex.IsMatch(value, @"\A[0-9a-f]{64}\z");
        if (completion is null || completion.GenerationId is null ||
            !Regex.IsMatch(completion.GenerationId, @"\A[0-9a-f]{32}\z") ||
            !Enum.IsDefined(completion.Outcome) || !Enum.IsDefined(completion.MethodEvidence) ||
            !Digest(completion.InputFingerprint) || !Digest(completion.InputHash) ||
            (completion.ManifestHash is not null && !Digest(completion.ManifestHash)))
            throw new ArgumentException("Invalid terminal metadata", nameof(completion));
        var diagnostic = completion.Diagnostic switch
        {
            GenerationDiagnostic.None => "No diagnostic.",
            GenerationDiagnostic.GenerationFailed => "Generation failed.",
            GenerationDiagnostic.Canceled => "Generation canceled.",
            GenerationDiagnostic.Sealed => "Generation sealed.",
            _ => throw new ArgumentException("Invalid diagnostic", nameof(completion))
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
