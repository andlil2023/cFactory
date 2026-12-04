using CFactory.Core;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    public async Task<string?> GetPassHistoryAsync(long runId, int? task)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT history FROM pass_history WHERE run_id=$run AND task_number=$task");
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", task ?? 0);
        return await cmd.ExecuteScalarAsync() as string;
    }

    public Task SetPassHistoryAsync(long runId, int? task, string? history) => WriteAsync(async conn =>
    {
        await using var cmd = Cmd(conn, history is null
            ? "DELETE FROM pass_history WHERE run_id=$run AND task_number=$task"
            : "INSERT INTO pass_history(run_id,task_number,history) VALUES($run,$task,$history) ON CONFLICT(run_id,task_number) DO UPDATE SET history=excluded.history");
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$task", task ?? 0);
        if (history is not null) cmd.Parameters.AddWithValue("$history", history);
        await cmd.ExecuteNonQueryAsync();
        return true;
    });
}
