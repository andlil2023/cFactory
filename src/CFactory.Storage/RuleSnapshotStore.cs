using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public async Task<RuleSnapshot?> GetRuleSnapshotAsync(long runId)
    {
        await using var conn = await OpenAsync();
        return await ReadRuleSnapshotAsync(conn, runId);
    }

    public Task<RuleSnapshot> CaptureRuleSnapshotAsync(long runId, RuleSnapshot candidate) => WriteAsync(async conn =>
    {
        await using var transaction = conn.BeginTransaction();
        await using (var cmd = Cmd(conn, """
            INSERT INTO rule_snapshots (run_id, format_version, revision, payload, source, captured_at)
            SELECT $run, $version, $revision, $payload,
                CASE WHEN $run <= last_legacy_run_id THEN 'post-upgrade-configured-folder'
                     ELSE 'configured-folder' END,
                $at
            FROM rule_snapshot_installation WHERE singleton = 1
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

        // Read the winner inside the transaction, but publish nothing until commit succeeds.
        var winner = await ReadRuleSnapshotAsync(conn, runId, transaction)
            ?? throw new InvalidDataException($"No rule snapshot was stored for run {runId}.");
        await transaction.CommitAsync();
        return winner;
    });

    private static async Task<RuleSnapshot?> ReadRuleSnapshotAsync(SqliteConnection conn, long runId,
        SqliteTransaction? transaction = null)
    {
        await using var cmd = Cmd(conn, "SELECT format_version, revision, payload FROM rule_snapshots WHERE run_id = $run");
        cmd.Transaction = transaction;
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        if (!await reader.ReadAsync()) return null;
        if (reader.GetValue(0) is not long version || version is not (1 or 2) ||
            reader.GetValue(1) is not string revision || reader.GetValue(2) is not string payload)
            throw new InvalidDataException($"Unsupported rule snapshot data for run {runId}.");
        var snapshot = RuleSnapshot.Restore(payload, revision);
        if (version != snapshot.Version)
            throw new InvalidDataException($"Unsupported rule snapshot version for run {runId}.");
        return snapshot;
    }
}
