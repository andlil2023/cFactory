using System.Text.Json;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage;

public sealed partial class SqliteRunStore
{
    private static string EnrollmentJson(IReadOnlyList<VerifyCommand> commands, string? repo, string? repoPath)
    {
        ArgumentNullException.ThrowIfNull(commands);
        if (commands.Count == 0 || string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(repoPath))
            throw new ArgumentException("Final verification enrollment requires a repository and a nonempty suite.");
        return JsonSerializer.Serialize(commands);
    }

    private static async Task InsertEnrollmentAsync(SqliteConnection conn, SqliteTransaction tx, long runId, string json)
    {
        await using var cmd = Cmd(conn, "INSERT INTO final_verification_enrollments (run_id, commands_json) VALUES ($run, $json)");
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$run", runId);
        cmd.Parameters.AddWithValue("$json", json);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<VerifyCommand>?> GetFinalVerificationEnrollmentAsync(long runId)
    {
        await using var conn = await OpenAsync();
        await using var cmd = Cmd(conn, "SELECT commands_json FROM final_verification_enrollments WHERE run_id = $run");
        cmd.Parameters.AddWithValue("$run", runId);
        var json = (string?)await cmd.ExecuteScalarAsync();
        return json is null ? null : JsonSerializer.Deserialize<List<VerifyCommand>>(json)
            ?? throw new InvalidOperationException("Invalid final verification enrollment.");
    }
}
