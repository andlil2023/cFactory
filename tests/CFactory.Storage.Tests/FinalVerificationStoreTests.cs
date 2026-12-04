using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class FinalVerificationStoreTests
{
    [Fact]
    public async Task Ordinary_enrollment_insert_failure_rolls_back_run()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "state.db");
        try
        {
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                await using (var connection = new SqliteConnection($"Data Source={path}"))
                {
                    await connection.OpenAsync();
                    await using var cmd = connection.CreateCommand();
                    cmd.CommandText = "CREATE TRIGGER reject_enrollment BEFORE INSERT ON final_verification_enrollments BEGIN SELECT RAISE(ABORT, 'rejected enrollment'); END;";
                    await cmd.ExecuteNonQueryAsync();
                }
                var error = await Assert.ThrowsAsync<SqliteException>(() => store.AddEnrolledRunAsync(
                    "text", "rollback", PbiSnapshot.Create("body"), "repo", "/repo",
                    [new VerifyCommand { Name = "build", Command = "dotnet" }]));
                Assert.Contains("rejected enrollment", error.Message);
            }
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.Empty(await reopened.ListRunsAsync());
            await using var check = new SqliteConnection($"Data Source={path}");
            await check.OpenAsync();
            await using var count = check.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM final_verification_enrollments";
            Assert.Equal(0L, (long)(await count.ExecuteScalarAsync())!);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Enrollment_round_trips_and_benchmark_insert_rolls_back_atomically()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "state.db");
        try
        {
            await using var store = new SqliteRunStore(path, TimeProvider.System);
            await store.InitializeAsync();
            var commands = new List<VerifyCommand> {
                new() { Name = "build", Command = "dotnet", Args = ["a b", "", "--x"], TimeoutMinutes = 7, Env = new() { ["SECRET"] = "%TEMPLATE%" } },
                new() { Name = "test", Command = "runner", Args = ["two"], TimeoutMinutes = 13 }
            };
            var run = await store.AddEnrolledRunAsync("text", "title", PbiSnapshot.Create("body"), "repo", "/repo", commands);
            commands[0].Args[0] = "changed";
            var plain = await store.AddRunAsync("text", "plain", PbiSnapshot.Create("body"));
            var spec = new BenchRunSpec("case", 1, "title", PbiSnapshot.Create("body"), "repo", "/repo", "abc", FinalVerification: commands);
            await store.CreateBenchAsync(null, 1, "{}", [spec]);
            await Assert.ThrowsAsync<ArgumentException>(() => store.CreateBenchAsync(null, 1, "{}", [spec, spec with { CaseName = "bad", FinalVerification = [] }]));
            Assert.Single(await store.ListBenchesAsync());
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.True((await reopened.GetRunAsync(run.Id))!.FinalVerificationEnrolled);
            Assert.False((await reopened.GetRunAsync(plain.Id))!.FinalVerificationEnrolled);
            Assert.Null(await reopened.GetFinalVerificationEnrollmentAsync(plain.Id));
            var saved = (await reopened.GetFinalVerificationEnrollmentAsync(run.Id))!;
            Assert.Equal(new[] { "build", "test" }, saved.Select(x => x.Name));
            Assert.Equal("dotnet", saved[0].Command);
            Assert.Equal(new[] { "a b", "", "--x" }, saved[0].Args);
            Assert.Equal(7, saved[0].TimeoutMinutes);
            Assert.Equal("%TEMPLATE%", saved[0].Env["SECRET"]);
            Assert.Equal(13, saved[1].TimeoutMinutes);
            var benchRun = (await reopened.ListRunsAsync()).Single(x => x.BenchId != null);
            Assert.True(benchRun.FinalVerificationEnrolled);
            Assert.Equal("changed", (await reopened.GetFinalVerificationEnrollmentAsync(benchRun.Id))![0].Args[0]);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
