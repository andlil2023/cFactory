using System.Globalization;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public async Task<ArtifactPolicyCapture?> GetArtifactPolicyAsync(long runId)
    {
        await using var conn = await OpenAsync();
        return await ReadArtifactPolicyAsync(conn, runId);
    }

    // Test seam: observe a timed-out acquisition before retrying with the normal timeout.
    internal Action? ArtifactTransactionContended { get; set; }

    private SqliteTransaction BeginArtifactTransaction(SqliteConnection conn)
    {
        if (ArtifactTransactionContended is null) return conn.BeginTransaction();
        var timeout = conn.DefaultTimeout;
        try
        {
            conn.DefaultTimeout = 1;
            return conn.BeginTransaction();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
        {
            ArtifactTransactionContended();
        }
        finally { conn.DefaultTimeout = timeout; }
        return conn.BeginTransaction();
    }

    public Task<ArtifactPolicyCapture> CaptureArtifactPolicyAsync(long runId, ArtifactPolicySnapshot candidate) => WriteAsync(async conn =>
    {
        await using var transaction = BeginArtifactTransaction(conn);
        await using (var cmd = Cmd(conn, """
            INSERT INTO artifact_policies (run_id, format_version, revision, payload, source, captured_at)
            SELECT $run, $version, $revision, $payload,
                CASE WHEN $run <= last_legacy_run_id THEN 'post-upgrade-baseline' ELSE 'native' END, $at
            FROM artifact_policy_installation WHERE singleton = 1
            ON CONFLICT(run_id) DO NOTHING
            """))
        {
            cmd.Transaction = transaction;
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$version", candidate.Version);
            cmd.Parameters.AddWithValue("$revision", candidate.Revision);
            cmd.Parameters.AddWithValue("$payload", candidate.Payload);
            cmd.Parameters.AddWithValue("$at", Now());
            await cmd.ExecuteNonQueryAsync();
        }
        var winner = await ReadArtifactPolicyAsync(conn, runId, transaction)
            ?? throw new InvalidDataException($"No artifact policy stored for run {runId}.");
        await transaction.CommitAsync();
        return winner;
    });

    private static async Task<ArtifactPolicyCapture?> ReadArtifactPolicyAsync(SqliteConnection conn, long runId, SqliteTransaction? transaction = null)
    {
        await using var cmd = Cmd(conn, "SELECT format_version, revision, payload, source, captured_at FROM artifact_policies WHERE run_id = $run");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        if (reader.GetValue(0) is not long version || version != ArtifactPolicySnapshot.FormatVersion ||
            reader.GetValue(1) is not string revision || reader.GetValue(2) is not string payload ||
            reader.GetValue(3) is not string source || reader.GetValue(4) is not string at ||
            !DateTimeOffset.TryParseExact(at, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var capturedAt))
            throw new InvalidDataException($"Invalid artifact policy data for run {runId}.");
        var origin = source switch { "native" => ArtifactPolicyOrigin.Native, "post-upgrade-baseline" => ArtifactPolicyOrigin.PostUpgradeBaseline,
            _ => throw new InvalidDataException("Invalid artifact policy origin.") };
        return new ArtifactPolicyCapture(ArtifactPolicySnapshot.Restore((int)version, payload, revision), origin, capturedAt);
    }
}
