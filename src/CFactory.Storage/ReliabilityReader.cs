using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.Data.Sqlite;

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

    public async Task<ReliabilityRunEvidence> LoadReliabilityMetricsAsync(ReliabilityRun run)
    {
        var id = run.Run.Id;
        // The scorecard only consumes panel reviews. Ordinary reviews go straight to the
        // verdict projection, without parsing their status enum, findings or criteria.
        await using var conn = await OpenAsync();
        var feedback = await ReadReliabilityFeedbackAsync(conn, id);
        var (tasks, exactlyNumbered) = await ReadReliabilityTasksAsync(conn, id);
        var legacy = new RunMetricsData(run.Run, await ListExecutionsAsync(id), tasks,
            await ListReplansAsync(id), feedback.Select(row => row.Stored).ToList(), await ListReviewsAsync(id, panelOnly: true),
            await ListVerifyResultsAsync(id), await GetSpecificationAsync(id), await ListPausesAsync(id),
            await ListInterventionsAsync(id), await GetPrOutcomeAsync(id));
        return new(legacy, await ReadFirstAttemptVerdictsAsync(conn, id), await ReadOuterExecutionsAsync(conn, id), feedback,
            exactlyNumbered, await ReadSatisfactionReviewsAsync(conn, id));
    }

    private static async Task<(List<PlanTask> All, List<PlanTask> ExactlyNumbered)> ReadReliabilityTasksAsync(
        SqliteConnection conn, long runId)
    {
        // Use the ordinary task projection for legacy figures, but only pass exact persisted
        // numbers to the satisfaction matcher. GetInt32 alone can coerce a fractional number.
        await using var cmd = Cmd(conn, $"""
            SELECT {TaskColumns}, typeof(number) = 'integer' AND number BETWEEN 1 AND $maxIdentity
            FROM tasks WHERE run_id = $run ORDER BY number
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var all = new List<PlanTask>();
        var exact = new List<PlanTask>();
        while (await reader.ReadAsync())
        {
            var hasExactNumber = reader.GetBoolean(reader.FieldCount - 1);
            var task = ReadTask(reader);
            all.Add(task);
            if (hasExactNumber) exact.Add(task);
        }
        return (all, exact);
    }

    private static async Task<IReadOnlyList<ReliabilitySatisfactionReview>> ReadSatisfactionReviewsAsync(
        SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, """
            SELECT id, task FROM executions
            WHERE run_id = $run AND stage COLLATE BINARY = 'already-satisfied-review' AND state = 'Succeeded'
                AND role COLLATE BINARY = 'review'
                AND typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var reviews = new List<ReliabilitySatisfactionReview>();
        while (await reader.ReadAsync()) reviews.Add(new(reader.GetInt64(0), reader.GetInt32(1)));
        return reviews;
    }

    private static async Task<IReadOnlyList<ReliabilityFeedbackRow>> ReadReliabilityFeedbackAsync(SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, """
            SELECT id, step, task, json FROM attempt_feedback WHERE run_id = $run ORDER BY id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<ReliabilityFeedbackRow>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.GetInt64(0), new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                AttemptFeedback.FromJson(reader.GetString(3)))));
        return rows;
    }

    private static async Task<IReadOnlyList<ReliabilityTaskReviewVerdict>> ReadFirstAttemptVerdictsAsync(
        SqliteConnection conn, long runId)
    {
        // Keep unreadable rows so that a readable duplicate cannot hide incomplete evidence for that task.
        await using var cmd = Cmd(conn, """
            SELECT task, CASE WHEN typeof(approved) = 'integer' AND approved IN (0, 1)
                                    AND (status IS NULL OR status IN ('Pass', 'Fail')) THEN approved END
            FROM reviews
            WHERE run_id = $run AND typeof(attempt) = 'integer' AND attempt = 1
                AND typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity
                AND reviewer IS NULL AND round IS NULL
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var verdicts = new List<ReliabilityTaskReviewVerdict>();
        while (await reader.ReadAsync())
            verdicts.Add(new(reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetBoolean(1)));
        return verdicts;
    }

    private static async Task<IReadOnlyList<ReliabilityOuterExecution>> ReadOuterExecutionsAsync(
        SqliteConnection conn, long runId)
    {
        // Stage, not role: verification repairs can also run with the implement role.
        // SQLite's INTEGER affinity permits other storage types. Validate before narrowing,
        // and keep every row so invalid task and attempt identities have different coverage.
        await using var cmd = Cmd(conn, """
            SELECT CASE WHEN typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity THEN task END,
                   CASE WHEN typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND $maxIdentity THEN attempt END
            FROM executions
            WHERE run_id = $run AND stage COLLATE BINARY = 'implement'
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<ReliabilityOuterExecution>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt32(1)));
        return rows;
    }
}
