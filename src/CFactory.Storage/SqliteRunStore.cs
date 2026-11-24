using System.Globalization;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed class SqliteRunStore(string dbPath, TimeProvider time) : IRunStore, IAsyncDisposable
{
    private const string RunColumns =
        "id, source, title, snapshot_text, snapshot_sha256, state, failure_reason, created_at, started_at, finished_at";

    private const string ExecutionColumns =
        "id, run_id, stage, role, model, state, started_at, finished_at, input_tokens, output_tokens, error";

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

    public async Task InitializeAsync()
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        await _writeLock.WaitAsync();
        try
        {
            await using var conn = await OpenAsync();
            await ExecAsync(conn, "PRAGMA journal_mode=WAL");
            await ExecAsync(conn, Schema.Create);
        }
        finally { _writeLock.Release(); }
    }

    public async Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO runs (source, title, snapshot_text, snapshot_sha256, state, created_at)
                VALUES ($source, $title, $text, $sha, $state, $now)
                RETURNING id
                """);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$text", snapshot.Text);
            cmd.Parameters.AddWithValue("$sha", snapshot.Sha256);
            cmd.Parameters.AddWithValue("$state", RunState.Queued.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            var id = (long)(await cmd.ExecuteScalarAsync())!;
            return (await GetRunAsync(conn, id))!;
        });
    }

    public async Task<Run?> GetRunAsync(long id)
    {
        await using var conn = await OpenAsync();
        return await GetRunAsync(conn, id);
    }

    public async Task<IReadOnlyList<Run>> ListRunsAsync()
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {RunColumns} FROM runs ORDER BY id");
        var list = new List<Run>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadRun(r));
        return list;
    }

    public async Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null)
    {
        return await WriteAsync(async conn =>
        {
            var current = await GetRunAsync(conn, id) ?? throw new KeyNotFoundException($"Run {id} not found.");
            if (!RunTransitions.CanTransition(current.State, state))
                throw new InvalidOperationException($"Illegal run transition {current.State} -> {state} for run {id}.");

            var now = Now();
            await using var cmd = Cmd(conn,
                """
                UPDATE runs SET
                    state = $state,
                    failure_reason = $reason,
                    started_at = CASE WHEN $state = 'Running' THEN $now ELSE started_at END,
                    finished_at = CASE WHEN $state IN ('Succeeded', 'Failed', 'Stopped') THEN $now ELSE finished_at END
                WHERE id = $id
                """);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$reason", (object?)failureReason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync();
            return (await GetRunAsync(conn, id))!;
        });
    }

    public async Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                INSERT INTO executions (run_id, stage, role, model, state, started_at)
                VALUES ($run, $stage, $role, $model, $state, $now)
                RETURNING id
                """);
            cmd.Parameters.AddWithValue("$run", runId);
            cmd.Parameters.AddWithValue("$stage", stage);
            cmd.Parameters.AddWithValue("$role", role);
            cmd.Parameters.AddWithValue("$model", model);
            cmd.Parameters.AddWithValue("$state", ExecutionState.Running.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            var id = (long)(await cmd.ExecuteScalarAsync())!;
            return (await GetExecutionAsync(conn, id))!;
        });
    }

    public async Task<AgentExecution> FinishExecutionAsync(
        long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error)
    {
        return await WriteAsync(async conn =>
        {
            await using var cmd = Cmd(conn,
                """
                UPDATE executions SET state = $state, finished_at = $now,
                    input_tokens = $in, output_tokens = $out, error = $error
                WHERE id = $id
                """);
            cmd.Parameters.AddWithValue("$state", state.ToString());
            cmd.Parameters.AddWithValue("$now", Now());
            cmd.Parameters.AddWithValue("$in", inputTokens);
            cmd.Parameters.AddWithValue("$out", outputTokens);
            cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$id", executionId);
            if (await cmd.ExecuteNonQueryAsync() == 0)
                throw new KeyNotFoundException($"Execution {executionId} not found.");
            return (await GetExecutionAsync(conn, executionId))!;
        });
    }

    public async Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text)
    {
        return await WriteAsync(async conn =>
        {
            var at = Now();
            await using var cmd = Cmd(conn,
                """
                INSERT INTO output_events (execution_id, seq, at, kind, text)
                VALUES ($exec, (SELECT COALESCE(MAX(seq), 0) + 1 FROM output_events WHERE execution_id = $exec),
                        $at, $kind, $text)
                RETURNING seq
                """);
            cmd.Parameters.AddWithValue("$exec", executionId);
            cmd.Parameters.AddWithValue("$at", at);
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$text", text);
            var seq = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            return new OutputEvent(executionId, seq, ParseTime(at), kind, text);
        });
    }

    public async Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, $"SELECT {ExecutionColumns} FROM executions WHERE run_id = $run ORDER BY id");
        cmd.Parameters.AddWithValue("$run", runId);
        var list = new List<AgentExecution>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(ReadExecution(r));
        return list;
    }

    public async Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn,
            "SELECT execution_id, seq, at, kind, text FROM output_events WHERE execution_id = $exec ORDER BY seq");
        cmd.Parameters.AddWithValue("$exec", executionId);
        var list = new List<OutputEvent>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
            list.Add(new OutputEvent(r.GetInt64(0), r.GetInt32(1), ParseTime(r.GetString(2)), r.GetString(3), r.GetString(4)));
        return list;
    }

    public async Task<int> FailInterruptedRunsAsync(string reason)
    {
        return await WriteAsync(async conn =>
        {
            var now = Now();
            await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync();

            await using (var execs = Cmd(conn,
                """
                UPDATE executions SET state = 'Failed', finished_at = $now, error = $reason
                WHERE state = 'Running' AND run_id IN (SELECT id FROM runs WHERE state = 'Running')
                """))
            {
                execs.Transaction = tx;
                execs.Parameters.AddWithValue("$now", now);
                execs.Parameters.AddWithValue("$reason", reason);
                await execs.ExecuteNonQueryAsync();
            }

            int count;
            await using (var runs = Cmd(conn,
                "UPDATE runs SET state = 'Failed', failure_reason = $reason, finished_at = $now WHERE state = 'Running'"))
            {
                runs.Transaction = tx;
                runs.Parameters.AddWithValue("$now", now);
                runs.Parameters.AddWithValue("$reason", reason);
                count = await runs.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
            return count;
        });
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        _writeLock.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<T> WriteAsync<T>(Func<SqliteConnection, Task<T>> work)
    {
        await _writeLock.WaitAsync();
        try
        {
            await using var conn = await OpenAsync();
            return await work(conn);
        }
        finally { _writeLock.Release(); }
    }

    private async Task<SqliteConnection> OpenAsync()
    {
        var conn = new SqliteConnection(_connectionString);
        try
        {
            await conn.OpenAsync();
            await ExecAsync(conn, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000");
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecAsync(SqliteConnection conn, string sql)
    {
        await using var cmd = Cmd(conn, sql);
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqliteCommand Cmd(SqliteConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd;
    }

    private static async Task<Run?> GetRunAsync(SqliteConnection conn, long id)
    {
        await using var cmd = Cmd(conn, $"SELECT {RunColumns} FROM runs WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadRun(r) : null;
    }

    private static async Task<AgentExecution?> GetExecutionAsync(SqliteConnection conn, long id)
    {
        await using var cmd = Cmd(conn, $"SELECT {ExecutionColumns} FROM executions WHERE id = $id");
        cmd.Parameters.AddWithValue("$id", id);
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? ReadExecution(r) : null;
    }

    private static Run ReadRun(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetString(2),
        new PbiSnapshot(r.GetString(3), r.GetString(4)),
        Enum.Parse<RunState>(r.GetString(5)),
        r.IsDBNull(6) ? null : r.GetString(6),
        ParseTime(r.GetString(7)),
        r.IsDBNull(8) ? null : ParseTime(r.GetString(8)),
        r.IsDBNull(9) ? null : ParseTime(r.GetString(9)));

    private static AgentExecution ReadExecution(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetString(4),
        Enum.Parse<ExecutionState>(r.GetString(5)),
        ParseTime(r.GetString(6)),
        r.IsDBNull(7) ? null : ParseTime(r.GetString(7)),
        r.GetInt32(8), r.GetInt32(9),
        r.IsDBNull(10) ? null : r.GetString(10));

    private string Now() => time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string s) =>
        DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
