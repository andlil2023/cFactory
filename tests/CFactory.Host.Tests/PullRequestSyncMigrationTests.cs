using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class PullRequestSyncMigrationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(13)]
    [InlineData(14)]
    public async Task Additive_migration_preserves_saved_runs_and_observations_round_trip(int legacyVersion)
    {
        var dir = Directory.CreateTempSubdirectory("cfactory-sync-tests-");
        var path = Path.Combine(dir.FullName, "runs.db");
        try
        {
            Run original;
            Run other;
            long execution;
            string related;
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                original = await PullRequestSyncTests.Seed(store, false);
                other = await store.AddRunAsync("text", "unrelated", PbiSnapshot.Create("other"));
                execution = await PullRequestObservationStoreTests.SeedRelatedAsync(store, original.Id);
                original = (await store.GetRunAsync(original.Id))!;
                related = await PullRequestObservationStoreTests.RelatedSnapshotAsync(store, original.Id, execution);
            }
            if (legacyVersion > 0)
            {
                await using var conn = new SqliteConnection($"Data Source={path}");
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE runs DROP COLUMN pr_status; ALTER TABLE runs DROP COLUMN pr_merged_at; ALTER TABLE runs DROP COLUMN pr_synced_at;"
                    + (legacyVersion == 13 ? "ALTER TABLE runs DROP COLUMN github_repository; ALTER TABLE runs DROP COLUMN hosting_provider;" : "")
                    + $"PRAGMA user_version={legacyVersion};";
                await cmd.ExecuteNonQueryAsync();
            }
            var merged = DateTimeOffset.Parse("2025-01-01T01:02:03Z");
            var synced = merged.AddMonths(2);
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                await store.InitializeAsync();
                Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(await store.GetRunAsync(original.Id)));
                Assert.Equal(related, await PullRequestObservationStoreTests.RelatedSnapshotAsync(store, original.Id, execution));
                var updated = await store.SetRunPullRequestObservationAsync(original.Id, "merged", merged, synced);
                Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(updated with { PullRequestStatus = null, PullRequestMergedAt = null, PullRequestSyncedAt = null }));
                Assert.Equal(other, await store.GetRunAsync(other.Id));
            }
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var read = (await store.GetRunAsync(original.Id))!;
                Assert.Equal("merged", read.PullRequestStatus);
                Assert.Equal(merged, read.PullRequestMergedAt);
                Assert.Equal(synced, read.PullRequestSyncedAt);
                Assert.Equal(other, await store.GetRunAsync(other.Id));
                Assert.Equal(related, await PullRequestObservationStoreTests.RelatedSnapshotAsync(store, original.Id, execution));
            }
            await using var check = new SqliteConnection($"Data Source={path}");
            await check.OpenAsync();
            await using var version = check.CreateCommand();
            version.CommandText = "PRAGMA user_version";
            Assert.Equal(15L, (long)(await version.ExecuteScalarAsync())!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }
}
