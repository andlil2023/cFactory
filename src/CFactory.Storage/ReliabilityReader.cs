using CFactory.Core.Metrics;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IReliabilityReader
{
    public async Task<IReadOnlyList<ReliabilityRun>> SelectReliabilityRunsAsync(MetricsFilter filter)
    {
        await using var conn = await OpenAsync();
        // Use the same timestamp parser as the run reader. SQLite's date functions can round
        // fractional seconds across midnight; comparing raw strings mishandles stored offsets.
        conn.CreateFunction<string?, int?>("utc_finish_day", value => value is null ? null :
            DateOnly.FromDateTime(ParseTime(value).UtcDateTime).DayNumber, isDeterministic: true);
        await using var cmd = Cmd(conn, $"""
            SELECT {RunColumns}, COALESCE((
                SELECT revision.reported FROM external_completion_revisions AS revision
                WHERE revision.run_id = run.id ORDER BY revision.id DESC LIMIT 1
            ), 0)
            FROM runs AS run
            WHERE run.repo IS NOT NULL AND run.finished_at IS NOT NULL
                AND run.state IN ('Succeeded', 'Failed', 'Stopped', 'NeedsClarification')
                AND ($includeBench OR run.bench_id IS NULL)
                AND ($repo IS NULL OR run.repo COLLATE BINARY = $repo)
                AND ($since IS NULL OR utc_finish_day(run.finished_at) >= $since)
                AND ($until IS NULL OR utc_finish_day(run.finished_at) <= $until)
                AND ($model IS NULL OR (
                    SELECT execution.model FROM executions AS execution
                    WHERE execution.run_id = run.id AND execution.role COLLATE BINARY = 'implement'
                    ORDER BY execution.id DESC LIMIT 1
                ) COLLATE BINARY = $model)
            ORDER BY run.id
            """);
        cmd.Parameters.AddWithValue("$includeBench", filter.IncludeBench);
        cmd.Parameters.AddWithValue("$repo", (object?)filter.Repo ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)filter.Model ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$since", (object?)filter.Since?.DayNumber ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$until", (object?)filter.Until?.DayNumber ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync();
        var runs = new List<ReliabilityRun>();
        while (await reader.ReadAsync())
            runs.Add(new(ReadRun(reader), reader.GetBoolean(reader.FieldCount - 1)));
        return runs;
    }

    public Task<RunMetricsData> LoadReliabilityMetricsAsync(ReliabilityRun run) => RunMetricsData.LoadAsync(this, run.Run);
}
