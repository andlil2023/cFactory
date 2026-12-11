using System.Globalization;
using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore : ITaskTimelineReader
{
    public async Task<TaskTimelineEvidence?> LoadTaskTimelineAsync(long runId, int taskNumber)
    {
        if (runId <= 0 || taskNumber <= 0) return null;
        await using var conn = await OpenAsync();
        var task = await ReadTimelineTaskAsync(conn, runId, taskNumber);
        if (task is null) return null;

        // Read persisted decisions/verdicts before their execution records. They can arrive while a run is active.
        var (taskReviews, panelReviews) = await ReadTimelineReviewsAsync(conn, runId, taskNumber);
        var feedback = await ReadTimelineFeedbackAsync(conn, runId, taskNumber);
        var replans = await ListReplansAsync(runId);
        var retries = await ReadTimelineRetriesAsync(conn, runId);
        var (taskExecutions, dispatches, routingExecutions, satisfactionReviews) = await ReadTimelineExecutionsAsync(conn, runId, taskNumber);
        var routing = new List<TaskTimelineRouting>();
        foreach (var execution in routingExecutions)
            routing.Add(new(execution.Id, await ReadTimelineRoutingAsync(conn, execution)));

        var relevant = taskReviews.SelectMany(r => r.BlockerIds).Concat((task.AssignedBlockers ?? []).Select(b => b.Id)).ToHashSet();
        var (plan, owners) = await ReadTimelineOwnersAsync(conn, runId, relevant);
        return new(task, taskExecutions, feedback, taskReviews, dispatches, replans, retries, routing,
            panelReviews, satisfactionReviews) { LatestPlan = plan, LatestAssignments = owners,
            ImplementationReceipts = await ReadRequestPoliciesAsync(runId, taskNumber) };
    }

    // Read only identities from the latest plan; never fetch other tasks' transcripts or finding text.
    private static async Task<(int? Plan, Dictionary<string, int[]> Owners)> ReadTimelineOwnersAsync(
        SqliteConnection conn, long runId, HashSet<string> relevant)
    {
        if (relevant.Count == 0) return (null, new());
        await using var cmd = Cmd(conn, """
            SELECT t.plan, t.number, CASE WHEN j.type = 'object' THEN json_extract(j.value, '$.id') END
            FROM tasks t LEFT JOIN json_each(CASE WHEN json_valid(t.assigned_blockers) THEN t.assigned_blockers END) j
            ON t.state <> 'Replaced'
            WHERE t.run_id = $run AND t.plan = (SELECT MAX(plan) FROM tasks WHERE run_id = $run)
            ORDER BY t.number
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        int? plan = null;
        var owners = new List<(string Id, int Task)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            plan = reader.GetInt32(0);
            if (reader.GetValue(2) is string id && relevant.Contains(id)) owners.Add((id, reader.GetInt32(1)));
        }
        return (plan, owners.GroupBy(o => o.Id).ToDictionary(g => g.Key, g => g.Select(o => o.Task).Distinct().ToArray()));
    }

    private static async Task<PlanTask?> ReadTimelineTaskAsync(SqliteConnection conn, long runId, int taskNumber)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT {TaskColumns} FROM tasks WHERE run_id = $run AND number = $task AND typeof(number) = 'integer'
            """);
        BindTimelineTarget(cmd, runId, taskNumber);
        await using var reader = await cmd.ExecuteReaderAsync();
        return await reader.ReadAsync() ? ReadTask(reader) : null;
    }

    private static async Task<(List<AgentExecution> Task, List<AgentExecution> Replan, List<AgentExecution> Routing,
        HashSet<ReliabilitySatisfactionReview> SatisfactionReviews)> ReadTimelineExecutionsAsync(
        SqliteConnection conn, long runId, int taskNumber)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT {ExecutionColumns}, typeof(task) = 'integer' AND task = $task,
                typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND {int.MaxValue},
                {SuccessfulSatisfactionReview}
            FROM executions WHERE run_id = $run AND (
                (typeof(task) = 'integer' AND task = $task) OR stage IN ('replan', 'replan-blocked-pair') OR
                (stage = $routing AND role = 'factory' AND state = 'Succeeded'))
            ORDER BY id
            """);
        BindTimelineTarget(cmd, runId, taskNumber);
        cmd.Parameters.AddWithValue("$routing", ReviewerRoutingRound.Stage);
        var task = new List<AgentExecution>();
        var replans = new List<AgentExecution>();
        var routing = new List<AgentExecution>();
        var satisfactionReviews = new HashSet<ReliabilitySatisfactionReview>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var execution = ReadExecution(reader);
            var isRouting = ReviewerRoutingRound.IsRoutingExecution(execution);
            if (execution.Stage is "replan" or "replan-blocked-pair") replans.Add(execution);
            else if (isRouting && execution.State == ExecutionState.Succeeded) routing.Add(execution);
            else if ((!isRouting || execution.State is ExecutionState.Failed or ExecutionState.Stopped or ExecutionState.Limited) &&
                !reader.IsDBNull(reader.FieldCount - 3) && reader.GetBoolean(reader.FieldCount - 3))
            {
                task.Add(reader.GetBoolean(reader.FieldCount - 2) ? execution : execution with { Attempt = 0 });
                if (reader.GetBoolean(reader.FieldCount - 1)) satisfactionReviews.Add(new(execution.Id, taskNumber));
            }
        }
        return (task, replans, routing, satisfactionReviews);
    }

    private static async Task<IReadOnlyList<TaskTimelineFeedback>> ReadTimelineFeedbackAsync(
        SqliteConnection conn, long runId, int taskNumber)
    {
        await using var cmd = Cmd(conn, """
            SELECT id, created_at, step, json FROM attempt_feedback
            WHERE run_id = $run AND typeof(task) = 'integer' AND task = $task ORDER BY id
            """);
        BindTimelineTarget(cmd, runId, taskNumber);
        var feedback = new List<TaskTimelineFeedback>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            AttemptFeedback? item;
            try { item = AttemptFeedback.FromJson(reader.GetString(3)); }
            catch (JsonException) { item = null; }
            feedback.Add(new(reader.GetInt64(0), ParseTime(reader.GetString(1)), reader.GetString(2), item));
        }
        return feedback;
    }

    private static async Task<(List<TaskTimelineReview> Task, List<TaskTimelineReview> Panel)> ReadTimelineReviewsAsync(
        SqliteConnection conn, long runId, int taskNumber)
    {
        await using var cmd = Cmd(conn, $"""
            SELECT id, execution_id, created_at,
                CASE WHEN typeof(attempt) = 'integer' AND attempt BETWEEN 1 AND {int.MaxValue} THEN attempt END,
                reviewer, round,
                CASE WHEN status = 'Error' THEN 'error (no verdict)' ELSE
                    CASE ({ConsistentReviewApproval}) WHEN 1 THEN 'approved' WHEN 0 THEN 'rejected' END
                END,
                summary, CASE WHEN typeof(findings) = 'text' THEN findings END,
                task IS NOT NULL, CASE WHEN task IS NULL AND reviewer IS NULL THEN criteria END
            FROM reviews WHERE run_id = $run AND (
                (typeof(task) = 'integer' AND task = $task AND reviewer IS NULL AND round IS NULL) OR
                (reviewer IS NOT NULL AND round IS NOT NULL) OR (task IS NULL AND reviewer IS NULL))
            ORDER BY id
            """);
        BindTimelineTarget(cmd, runId, taskNumber);
        var taskReviews = new List<TaskTimelineReview>();
        var panelReviews = new List<TaskTimelineReview>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var reviewer = Text(reader, 4);
            var hasTask = reader.GetBoolean(9);
            var ordinary = reviewer is null && hasTask;
            if (reviewer is null && !ordinary &&
                !Review.IsLegacyFinalAcceptance(hasTask, false, HasTimelineCriteria(Text(reader, 10)))) continue;

            var at = DateTimeOffset.TryParse(Text(reader, 2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var time)
                ? (DateTimeOffset?)time : null;
            (ordinary ? taskReviews : panelReviews).Add(new(reader.GetInt64(0), reader.GetInt64(1), at,
                reader.IsDBNull(3) ? null : reader.GetInt32(3), reviewer, reader.IsDBNull(5) ? null : reader.GetInt32(5),
                Text(reader, 6), reader.GetString(7), ReadDisplayFindings(Text(reader, 8))));
        }
        return (taskReviews, panelReviews);
    }

    private static bool HasTimelineCriteria(string? json)
    {
        if (json is null) return false;
        try { return JsonSerializer.Deserialize<StoredCriterionResult[]>(json, FindingJson) is { Length: > 0 } criteria
            && criteria.All(c => c is not null); }
        catch (JsonException) { return false; }
    }

    private static async Task<IReadOnlyList<Intervention>> ReadTimelineRetriesAsync(SqliteConnection conn, long runId)
    {
        await using var cmd = Cmd(conn, "SELECT id, at, note FROM interventions WHERE run_id = $run AND kind = 'retry' ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var retries = new List<Intervention>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            retries.Add(new(reader.GetInt64(0), runId, "retry", ParseTime(reader.GetString(1)), Text(reader, 2)));
        return retries;
    }

    private static async Task<ReviewerRoutingRound?> ReadTimelineRoutingAsync(SqliteConnection conn, AgentExecution execution)
    {
        // Do not load transcripts or prompts. ReadCommitted applies the same commit rule as run detail.
        await using var cmd = Cmd(conn, """
            SELECT seq, at, text FROM output_events WHERE execution_id = $id AND kind = $kind ORDER BY seq LIMIT 2
            """);
        cmd.Parameters.AddWithValue("$id", execution.Id);
        cmd.Parameters.AddWithValue("$kind", ReviewerRoutingRound.OutputKind);
        await using var reader = await cmd.ExecuteReaderAsync();
        try
        {
            var output = new List<OutputEvent>();
            while (await reader.ReadAsync())
                output.Add(new(execution.Id, reader.GetInt32(0), ParseTime(reader.GetString(1)),
                    ReviewerRoutingRound.OutputKind, reader.GetString(2)));
            if (output.Count != 1) return null;
            var round = ReviewerRoutingRound.ReadCommitted(execution, output);
            return round is { Round: > 0, Decisions: not null } && round.Decisions.All(d => d is not null &&
                !string.IsNullOrWhiteSpace(d.Name) && d.Reason is not null) ? round : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static void BindTimelineTarget(SqliteCommand cmd, long runId, int taskNumber)
    {
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", taskNumber);
    }
}
