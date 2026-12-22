using System.Globalization;
using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : IReliabilityReader, IScorecardPanelReader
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
                WHERE revision.run_id = runs.id ORDER BY revision.id DESC LIMIT 1
            ), 0)
            FROM runs
            WHERE runs.repo IS NOT NULL AND runs.finished_at IS NOT NULL
                AND runs.state IN ('Succeeded', 'Failed', 'Stopped', 'NeedsClarification')
                AND ($includeBench OR runs.bench_id IS NULL)
                AND ($repo IS NULL OR runs.repo COLLATE BINARY = $repo)
                AND ($since IS NULL OR utc_finish_day(runs.finished_at) >= $since)
                AND ($until IS NULL OR utc_finish_day(runs.finished_at) <= $until)
                AND ($model IS NULL OR (
                    SELECT execution.model FROM executions AS execution
                    WHERE execution.run_id = runs.id AND execution.role COLLATE BINARY = 'implement'
                    ORDER BY execution.id DESC LIMIT 1
                ) COLLATE BINARY = $model)
            ORDER BY runs.id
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
        // The scorecard only consumes panel reviews. Ordinary verdict and repair projections
        // read only the fields they need and do not load execution output.
        await using var conn = await OpenAsync();
        var feedback = await ReadReliabilityFeedbackAsync(conn, id);
        var (tasks, exactlyNumbered) = await ReadReliabilityTasksAsync(conn, id);
        var (executions, invalidTaskNumbers) = await ReadReliabilityExecutionsAsync(conn, id);
        var legacy = new RunMetricsData(run.Run, executions, tasks,
            await ListReplansAsync(id), feedback.Select(row => row.Stored).ToList(), await ReadScorecardPanelAsync(conn, id),
            await ListVerifyResultsAsync(id), await GetSpecificationAsync(id), await ListPausesAsync(id),
            await ListInterventionsAsync(id), await GetPrOutcomeAsync(id));
        var (ordinaryReviews, runReviews, unattributedReviews) = await ReadReliabilityReviewsAsync(conn, id);
        return new(legacy, await ReadFirstAttemptVerdictsAsync(conn, id), await ReadOuterExecutionsAsync(conn, id), feedback,
            exactlyNumbered, await ReadSatisfactionReviewsAsync(conn, id))
        {
            OrdinaryReviews = ordinaryReviews,
            RunReviews = runReviews,
            PanelReviews = await ReadReliabilityPanelReviewsAsync(conn, id),
            PanelAssignments = await ReadReliabilityPanelAssignmentsAsync(conn, id),
            UnattributedOrdinaryReviewIds = unattributedReviews,
            ExecutionsWithInvalidTaskNumbers = invalidTaskNumbers,
        };
    }

    public async Task<IReadOnlyList<ScorecardPanelReview>> ListScorecardPanelAsync(long runId)
    {
        await using var conn = await OpenAsync();
        return await ReadScorecardPanelAsync(conn, runId);
    }

    private static async Task<IReadOnlyList<ScorecardPanelReview>> ReadScorecardPanelAsync(SqliteConnection conn, long runId)
    {
        // Scorecards consume panel identity and status, not individual findings or their timestamps.
        await using var cmd = Cmd(conn, """
            SELECT id, reviewer, round, status FROM reviews
            WHERE run_id = $run AND reviewer IS NOT NULL AND round IS NOT NULL ORDER BY id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<ScorecardPanelReview>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.GetInt64(0), reader.GetString(1), reader.GetInt32(2),
                ReadDisplayStatus(Text(reader, 3))));
        return rows;
    }

    private static ReviewStatus? ReadDisplayStatus(string? value) => value switch
    {
        nameof(ReviewStatus.Pass) => ReviewStatus.Pass,
        nameof(ReviewStatus.Fail) => ReviewStatus.Fail,
        nameof(ReviewStatus.Error) => ReviewStatus.Error,
        _ => null,
    };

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

    private const string SuccessfulSatisfactionReview = """
        stage COLLATE BINARY = 'already-satisfied-review' AND state = 'Succeeded' AND role COLLATE BINARY = 'review'
        """;

    private static async Task<IReadOnlyList<ReliabilitySatisfactionReview>> ReadSatisfactionReviewsAsync(
        SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT id, task FROM executions
            WHERE run_id = $run AND {SuccessfulSatisfactionReview}
                AND typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var reviews = new List<ReliabilitySatisfactionReview>();
        while (await reader.ReadAsync()) reviews.Add(new(reader.GetInt64(0), reader.GetInt32(1)));
        return reviews;
    }

    private static async Task<(List<AgentExecution> Executions, HashSet<long> InvalidTaskNumbers)> ReadReliabilityExecutionsAsync(
        SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT {ExecutionColumns}, task IS NULL OR (typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity)
            FROM executions WHERE run_id = $run ORDER BY id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var executions = new List<AgentExecution>();
        var invalid = new HashSet<long>();
        while (await reader.ReadAsync())
        {
            var execution = ReadExecution(reader);
            executions.Add(execution);
            if (!reader.GetBoolean(reader.FieldCount - 1)) invalid.Add(execution.Id);
        }
        return (executions, invalid);
    }

    private static async Task<IReadOnlyList<ReliabilityFeedbackRow>> ReadReliabilityFeedbackAsync(SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, """
            SELECT id, step, task, json, task IS NULL OR (typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity),
                   CASE WHEN typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND $maxIdentity THEN attempt END
            FROM attempt_feedback WHERE run_id = $run ORDER BY id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<ReliabilityFeedbackRow>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.GetInt64(0), new(reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                AttemptFeedback.FromJson(reader.GetString(3))), reader.GetBoolean(4))
            {
                PersistedAttempt = reader.IsDBNull(5) ? null : reader.GetInt32(5),
            });
        return rows;
    }

    private const string ConsistentReviewApproval = """
        CASE WHEN typeof(approved) = 'integer' THEN CASE
            WHEN approved = 1 AND (status IS NULL OR status = 'Pass') THEN 1
            WHEN approved = 0 AND (status IS NULL OR status = 'Fail') THEN 0 END END
        """;

    private static async Task<IReadOnlyList<ReliabilityTaskReviewVerdict>> ReadFirstAttemptVerdictsAsync(
        SqliteConnection conn, long runId)
    {
        // Keep unreadable rows so that a readable duplicate cannot hide incomplete evidence for that task.
        await using var cmd = Cmd(conn, $"""
            SELECT task, {ConsistentReviewApproval}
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

    private static async Task<(List<ReliabilityOrdinaryReview> Ordinary, List<ReliabilityRunReview> Run,
        List<long> Unattributed)> ReadReliabilityReviewsAsync(SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT id, execution_id, CASE WHEN reviewer IS NULL AND round IS NULL
                       AND typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity THEN task END,
                   created_at, {ConsistentReviewApproval}, CASE WHEN typeof(findings) = 'text' THEN findings END,
                   CASE WHEN typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND $maxIdentity THEN attempt END,
                   EXISTS (SELECT 1 FROM executions AS e WHERE e.id = reviews.execution_id AND e.run_id = $run
                       AND e.stage = 'review' AND e.role = 'review' AND e.state = 'Succeeded'
                       AND typeof(e.task) = 'integer' AND e.task = reviews.task
                       AND typeof(e.attempt) = 'integer' AND e.attempt = reviews.attempt),
                   reviewer IS NULL AND round IS NULL AND (task IS NOT NULL OR EXISTS (
                       SELECT 1 FROM executions AS e WHERE e.id = reviews.execution_id AND e.run_id = $run
                           AND e.stage = 'review' AND e.role = 'review')),
                   task IS NULL OR (reviewer IS NOT NULL AND round IS NOT NULL),
                   COUNT(*) FILTER (WHERE reviewer IS NULL AND round IS NULL)
                       OVER (PARTITION BY execution_id) > 1
            FROM reviews
            WHERE run_id = $run AND (task IS NULL OR (reviewer IS NOT NULL AND round IS NOT NULL) OR
                (reviewer IS NULL AND round IS NULL))
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var ordinary = new List<ReliabilityOrdinaryReview>();
        var run = new List<ReliabilityRunReview>();
        var unattributed = new List<long>();
        while (await reader.ReadAsync())
        {
            var numbered = !reader.IsDBNull(2);
            if (!numbered && reader.GetBoolean(8)) unattributed.Add(reader.GetInt64(0));
            if (!numbered && !reader.GetBoolean(9)) continue;
            var at = DateTimeOffset.TryParse(Text(reader, 3), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? (DateTimeOffset?)time : null;
            var findings = ReadDisplayFindings(Text(reader, 5), includeRecheck: numbered);
            if (!numbered) run.Add(new(reader.GetInt64(0), at, findings));
            else ordinary.Add(new(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2), at,
                reader.IsDBNull(4) ? null : reader.GetBoolean(4), findings)
            {
                Attempt = reader.IsDBNull(6) ? null : reader.GetInt32(6),
                HasMatchingExecution = reader.GetBoolean(7),
                HasConflictingExecutionRows = reader.GetBoolean(10),
            });
        }
        return (ordinary, run, unattributed);
    }

    private static IReadOnlyList<ReviewFinding>? ReadDisplayFindings(string? json, bool includeRecheck = false)
    {
        if (json is null) return null;
        try
        {
            if (JsonSerializer.Deserialize<StoredFinding?[]>(json, FindingJson) is not { } stored) return null;
            var findings = new List<ReviewFinding>(stored.Length);
            foreach (var finding in stored)
            {
                if (finding is null || string.IsNullOrWhiteSpace(finding.Problem)) return null;
                var severity = finding.Severity switch
                {
                    string name when name.Equals(nameof(RuleSeverity.Must), StringComparison.OrdinalIgnoreCase) => RuleSeverity.Must,
                    string name when name.Equals(nameof(RuleSeverity.Should), StringComparison.OrdinalIgnoreCase) => RuleSeverity.Should,
                    _ => (RuleSeverity?)null,
                };
                if (severity is null) return null;
                findings.Add(new(severity.Value, finding.Rule, finding.File, finding.Line, finding.Problem, finding.Fix,
                    finding.Criterion, finding.Origin) { History = finding.History, CriterionEvidence = finding.CriterionEvidence,
                        CriterionDemotionReason = finding.CriterionDemotionReason, Grounding = finding.Grounding,
                        Recheck = includeRecheck ? finding.Recheck : null });
            }
            return findings;
        }
        catch (JsonException)
        {
            // Legacy or malformed findings are unavailable, not an empty verdict or a failed report.
            return null;
        }
    }

    private static async Task<IReadOnlyList<ReliabilityOuterExecution>> ReadOuterExecutionsAsync(
        SqliteConnection conn, long runId)
    {
        // Stage, not role: verification repairs can also run with the implement role.
        // SQLite's INTEGER affinity permits other storage types. Validate before narrowing,
        // and keep every row so invalid task and attempt identities have different coverage.
        await using var cmd = Cmd(conn, """
            SELECT id, CASE WHEN typeof(task) = 'integer' AND task BETWEEN 1 AND $maxIdentity THEN task END,
                   CASE WHEN typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND $maxIdentity THEN attempt END
            FROM executions
            WHERE run_id = $run AND stage COLLATE BINARY = 'implement'
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$maxIdentity", int.MaxValue);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<ReliabilityOuterExecution>();
        while (await reader.ReadAsync())
            rows.Add(new(reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt32(2),
                reader.GetInt64(0)));
        return rows;
    }
}
