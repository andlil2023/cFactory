using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class GenerationHistoryStoreTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task History_is_run_scoped_in_reservation_order_and_preserves_all_states_after_reopen()
    {
        var path = Path.GetTempFileName();
        var time = DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        var parent = new string('a', 40);
        var fingerprint = new string('b', 64);
        var hash = new string('c', 64);
        var manifest = new string('d', 64);
        // Neither run's IDs are monotone in reservation order.
        var ids = new[] { 'f', 'd', 'b', '9', 'e', 'c', 'a' }.Select(c => new string(c, 32)).ToArray();
        var policy = ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig { Enabled = true, MaxCallsPerAttempt = 6,
            Projects = new() { ["app"] = new() { Project = "App.csproj" } },
            AllowedDestinations = ["out/**"], ProtectedPaths = ["protected/**"], AllowedExtensions = [".txt"] });
        try
        {
            var clock = new Clock();
            await using var store = new SqliteRunStore(path, clock);
            await store.InitializeAsync();
            async Task Sql(string sql)
            {
                await using var conn = new SqliteConnection($"Data Source={path}");
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = sql;
                await cmd.ExecuteNonQueryAsync();
            }
            await Sql("INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES (1,'text','run','body','hash','Running','2026'),(2,'text','run','body','hash','Running','2026'); INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task) VALUES (1,1,'implement','implement','model','Running','2026',1,1),(2,2,'implement','implement','model','Running','2026',1,1)");
            await store.CaptureArtifactPolicyAsync(1, policy);
            await store.CaptureArtifactPolicyAsync(2, policy);
            var runs = new[] { 1, 2, 1, 2, 1, 1, 2 };
            for (var i = 0; i < runs.Length; i++)
            {
                var run = runs[i];
                var request = new GenerationReservationRequest(run, 1, 1, run, policy.Revision, "app", "Example.Tests.Method", i == 2 ? "baseline" : "current", parent);
                var grant = await store.ReserveGenerationAsync(request);
                Assert.NotNull(grant.GenerationId);
                await Sql($"UPDATE generation_reservations SET generation_id='{ids[i]}' WHERE generation_id='{grant.GenerationId}'");
            }
            var outcomes = new GenerationOutcome?[] { null, GenerationOutcome.Sealed, GenerationOutcome.Failed, GenerationOutcome.Canceled, GenerationOutcome.Canceled, GenerationOutcome.Sealed, GenerationOutcome.Failed };
            for (var i = ids.Length - 1; i >= 1; i--)
            {
                clock.Now = time.AddMinutes(ids.Length - i);
                var outcome = outcomes[i]!.Value;
                var diagnostic = outcome switch { GenerationOutcome.Failed => GenerationDiagnostic.GenerationFailed, GenerationOutcome.Canceled => GenerationDiagnostic.Canceled, _ => GenerationDiagnostic.Sealed };
                Assert.True(await store.CompleteGenerationAsync(new(ids[i], outcome, diagnostic, fingerprint, hash, GenerationMethodEvidence.Completed, outcome == GenerationOutcome.Sealed ? manifest : null)));
            }
            GenerationHistoryRecord Expected(int i)
            {
                var outcome = outcomes[i];
                var summary = outcome switch { GenerationOutcome.Failed => "Generation failed.", GenerationOutcome.Canceled => "Generation canceled.", _ => "Generation sealed." };
                var result = outcome is null ? null : new GenerationHistoryResult(outcome.Value, summary, fingerprint, hash, GenerationMethodEvidence.Completed, outcome == GenerationOutcome.Sealed ? manifest : null);
                return new(i + 1, ids[i], runs[i], 1, 1, runs[i], policy.Revision, "app", "Example.Tests.Method", i == 2 ? "baseline" : "current", parent, time, outcome is null ? null : time.AddMinutes(ids.Length - i), result);
            }
            async Task Check(IGenerationResultStore reader)
            {
                Assert.Equal(new[] { Expected(0), Expected(2), Expected(4), Expected(5) }, await reader.GetGenerationHistoryAsync(1));
                Assert.Equal(new[] { Expected(1), Expected(3), Expected(6) }, await reader.GetGenerationHistoryAsync(2));
                Assert.Empty(await reader.GetGenerationHistoryAsync(3));
            }
            await Check(store);
            await store.DisposeAsync();
            await using var reopened = new SqliteRunStore(path, new Clock());
            await reopened.InitializeAsync();
            await Check(reopened);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
