using System.Globalization;
using System.Text.Json;
using CFactory.Core.Metrics;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    private static async Task<IReadOnlyList<ReliabilityPanelReview>> ReadReliabilityPanelReviewsAsync(SqliteConnection conn, long runId)
    {
        // Count every scoped row before choosing panel metadata, so an ordinary row cannot hide
        // a conflicting verdict on the same execution. This does not widen scorecard inputs.
        await using var command = Cmd(conn, $"""
            SELECT id,
                   CASE WHEN typeof(execution_id) = 'integer' AND execution_id > 0 THEN execution_id END,
                   CASE WHEN typeof(round) = 'integer' AND round BETWEEN 1 AND $max THEN round END,
                   CASE WHEN typeof(reviewer) = 'text' THEN reviewer END,
                   created_at, status, CASE WHEN typeof(findings) = 'text' THEN findings END,
                   {ConsistentReviewApproval}, task IS NULL,
                   reviewer IS NOT NULL OR round IS NOT NULL,
                   COUNT(*) OVER (PARTITION BY execution_id)
            FROM reviews WHERE run_id = $run ORDER BY id
            """);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$max", int.MaxValue);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<ReliabilityPanelReview>();
        while (await reader.ReadAsync())
        {
            if (!reader.GetBoolean(9)) continue;
            var at = DateTimeOffset.TryParse(Text(reader, 4), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? (DateTimeOffset?)time : null;
            result.Add(new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), Text(reader, 3), at,
                ReadDisplayStatus(Text(reader, 5)), reader.IsDBNull(7) ? null : reader.GetBoolean(7),
                ReadDisplayFindings(Text(reader, 6)), reader.GetBoolean(8), reader.GetInt64(10) > 1));
        }
        return result;
    }

    private static async Task<IReadOnlyList<ReliabilityPanelAssignment>?> ReadReliabilityPanelAssignmentsAsync(SqliteConnection conn, long runId)
    {
        await using (var capability = Cmd(conn, "SELECT 1 FROM sqlite_master WHERE type='table' AND name='panel_repair_assignments'"))
            if (await capability.ExecuteScalarAsync() is null) return null;
        // The context payload is deliberately not loaded: unmet criteria are not finding members.
        // Exact SQL task/round checks precede narrowing; descriptions are never ownership evidence.
        await using var command = Cmd(conn, """
            SELECT CASE WHEN typeof(a.task_number) = 'integer' AND a.task_number BETWEEN 1 AND $max
                       AND typeof(t.number) = 'integer' AND t.number = a.task_number THEN a.task_number END,
                   CASE WHEN typeof(t.fix_round) = 'integer' AND t.fix_round BETWEEN 1 AND $max THEN t.fix_round END,
                   CASE WHEN typeof(a.findings) = 'text' THEN a.findings END
            FROM panel_repair_assignments AS a
            LEFT JOIN tasks AS t ON t.run_id = a.run_id AND t.number = a.task_number
            WHERE a.run_id = $run ORDER BY a.task_number
            """);
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$max", int.MaxValue);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<ReliabilityPanelAssignment>();
        while (await reader.ReadAsync())
        {
            IReadOnlyList<string>? findings = null;
            try
            {
                if (Text(reader, 2) is { } json)
                {
                    var values = JsonSerializer.Deserialize<string[]>(json, FindingJson);
                    if (values is not null && values.All(value => value is not null)) findings = values;
                }
            }
            catch (JsonException) { /* Unavailable assignment evidence is not an empty assignment. */ }
            rows.Add(new(rows.Count, reader.IsDBNull(0) ? null : reader.GetInt32(0),
                reader.IsDBNull(1) ? null : reader.GetInt32(1), findings));
        }
        return rows;
    }
}
