using System.Text.Json;
using System.Text.Json.Serialization;
using CFactory.Core;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    private const int RequestPolicyVersion = 1;
    private static readonly JsonSerializerOptions SelectionReadOptions = new() { AllowDuplicateProperties = false };

    // Only the occurrence coordinates are stored here. The private snapshot remains the authority for IDs and definitions.
    private sealed record StoredRequestRule(
        [property: JsonRequired] int Position,
        [property: JsonRequired] string Revision);

    // Test synchronization runs after the failed attempt has released SQLite resources.
    internal Action<RequestPolicyReceipt>? OnRequestPolicyWriteContention { get; set; }
    internal TimeProvider PolicyWriteTimeProvider { get; set; } = TimeProvider.System;

    public async Task SaveRequestPolicyAsync(RequestPolicyReceipt receipt, CancellationToken ct = default)
    {
        var clock = PolicyWriteTimeProvider;
        var started = clock.GetTimestamp();
        var retryWindow = TimeSpan.FromMilliseconds(200);
        while (true)
        {
            try
            {
                await Task.Run(() => WriteRequestPolicy(receipt, ct), ct).ConfigureAwait(false);
                return;
            }
            catch (SqliteException e) when ((e.SqliteErrorCode & 0xFF) is raw.SQLITE_BUSY or raw.SQLITE_LOCKED)
            {
                OnRequestPolicyWriteContention?.Invoke(receipt);
                // Release the statement and connection between attempts. Never queue behind the main
                // store's writer or wait indefinitely for a lock the runner itself might release.
                if (clock.GetElapsedTime(started) >= retryWindow) throw;
                await Task.Delay(TimeSpan.FromMilliseconds(10), ct).ConfigureAwait(false);
                if (clock.GetElapsedTime(started) >= retryWindow) throw;
            }
        }
    }

    private void WriteRequestPolicy(RequestPolicyReceipt receipt, CancellationToken ct)
    {
        // A separate pool and a native non-waiting statement avoid the managed SQLite command
        // retry loop (a CommandTimeout of zero would make that loop unbounded).
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder(_connectionString)
        {
            DefaultTimeout = 1,
            ForeignKeys = true,
        }.ToString());
        conn.Open();
        ct.ThrowIfCancellationRequested();
        var db = conn.Handle!;
        Check(raw.sqlite3_busy_timeout(db, 0), raw.SQLITE_OK);
        // A delayed observation must not replace a more conclusive receipt for this execution.
        var code = raw.sqlite3_prepare_v2(db, """
            INSERT INTO request_policy_receipts (execution_id, format_version, prepared, dispatch,
                policy_revision, included_rules, reviewer, review_round)
            SELECT id, ?2, ?3, ?4, ?5, ?6, ?7, ?8
            FROM executions WHERE id = ?1 AND role <> 'factory'
            ON CONFLICT(execution_id) DO UPDATE SET prepared = excluded.prepared, dispatch = excluded.dispatch,
                policy_revision = excluded.policy_revision, included_rules = excluded.included_rules,
                reviewer = excluded.reviewer, review_round = excluded.review_round
            WHERE request_policy_receipts.format_version = excluded.format_version
              AND (request_policy_receipts.dispatch = 'IntentRecorded' OR request_policy_receipts.dispatch = excluded.dispatch)
            """, out var statement);
        using (statement)
        {
            Check(code, raw.SQLITE_OK);
            Check(raw.sqlite3_bind_int64(statement, 1, receipt.ExecutionId), raw.SQLITE_OK);
            Check(raw.sqlite3_bind_int(statement, 2, RequestPolicyVersion), raw.SQLITE_OK);
            Check(raw.sqlite3_bind_int(statement, 3, receipt.Prepared switch
            {
                true => 1,
                false => 0,
                null => throw new ArgumentException("Writes require a known preparation state.", nameof(receipt)),
            }), raw.SQLITE_OK);
            BindText(4, receipt.Dispatch.ToString());
            BindText(5, receipt.PolicyRevision);
            BindText(6, receipt.IncludedRules is null ? null :
                JsonSerializer.Serialize(receipt.IncludedRules.Select(r => new StoredRequestRule(r.Position, r.Revision)).ToArray()));
            BindText(7, receipt.Reviewer);
            Check(receipt.Round is int round ? raw.sqlite3_bind_int(statement, 8, round) : raw.sqlite3_bind_null(statement, 8), raw.SQLITE_OK);
            ct.ThrowIfCancellationRequested();
            Check(raw.sqlite3_step(statement), raw.SQLITE_DONE);
        }

        void BindText(int index, string? value) => Check(value is null ? raw.sqlite3_bind_null(statement, index) :
            raw.sqlite3_bind_text(statement, index, value), raw.SQLITE_OK);
        static void Check(int actual, int expected)
        {
            if (actual != expected) throw new SqliteException("Could not record request policy evidence.", actual);
        }
    }

    public Task<IReadOnlyList<RequestPolicyReceipt>> ListRequestPoliciesAsync(long runId) => ReadRequestPoliciesAsync(runId, null);

    private async Task<IReadOnlyList<RequestPolicyReceipt>> ReadRequestPoliciesAsync(long runId, int? implementationTask)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, """
            SELECT p.execution_id, p.prepared, p.dispatch, p.policy_revision, p.included_rules, p.reviewer, p.review_round
            FROM executions e JOIN request_policy_receipts p ON p.execution_id = e.id
            WHERE e.run_id = $run AND e.role <> 'factory' AND p.format_version = $version
              AND ($task IS NULL OR (e.task = $task AND e.stage = 'implement' AND e.role = 'implement'))
            ORDER BY e.id
            """);
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$version", RequestPolicyVersion);
        cmd.Parameters.AddWithValue("$task", (object?)implementationTask ?? DBNull.Value);
        var receipts = new List<RequestPolicyReceipt>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var dispatch = (reader.GetValue(2) as string) switch
            {
                nameof(RequestDispatchEvidence.NotDispatched) => RequestDispatchEvidence.NotDispatched,
                nameof(RequestDispatchEvidence.IntentRecorded) => RequestDispatchEvidence.IntentRecorded,
                nameof(RequestDispatchEvidence.RunnerReturned) => RequestDispatchEvidence.RunnerReturned,
                _ => RequestDispatchEvidence.Unknown,
            };
            bool? prepared = reader.GetValue(1) switch { 0L => false, 1L => true, _ => null };
            // An unreadable field need not discredit the other axis. Explicit disagreement discredits both.
            if (prepared == false && dispatch is (RequestDispatchEvidence.IntentRecorded or RequestDispatchEvidence.RunnerReturned))
            {
                prepared = null;
                dispatch = RequestDispatchEvidence.Unknown;
            }
            var revision = reader.GetValue(3);
            int? reviewRound = reader.GetValue(6) is long round && round > 0 && round <= int.MaxValue ? (int)round : null;
            receipts.Add(new RequestPolicyReceipt(reader.GetInt64(0), prepared, dispatch,
                revision as string, prepared == true && (revision is string or DBNull) ? ReadSelection(reader.GetValue(4) as string) : null,
                reader.GetValue(5) as string, reviewRound));
        }
        return receipts;
    }

    private static IReadOnlyList<RequestRuleReference>? ReadSelection(string? json)
    {
        if (json is null) return null;
        try
        {
            var rules = JsonSerializer.Deserialize<StoredRequestRule[]>(json, SelectionReadOptions);
            if (rules is null || rules.Any(r => r is null || r.Position < 0 || string.IsNullOrEmpty(r.Revision))) return null;
            return rules.Select(r => new RequestRuleReference(r.Position, r.Revision)).ToArray();
        }
        catch (JsonException)
        {
            // A damaged selection does not invalidate independently recorded local dispatch evidence.
            return null;
        }
    }
}
