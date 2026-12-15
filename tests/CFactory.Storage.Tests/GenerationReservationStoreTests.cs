using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class GenerationReservationStoreTests
{
    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-01-02T00:00:00Z");
    }

    private sealed class BlockingClock : TimeProvider
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new(false);
        public override DateTimeOffset GetUtcNow()
        {
            Entered.TrySetResult(true);
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Reservation was not released");
            return DateTimeOffset.Parse("2026-01-02T00:00:00Z");
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public string Path { get; } = System.IO.Path.GetTempFileName();
        public SqliteRunStore Store { get; }
        public ArtifactPolicySnapshot Policy { get; }
        public GenerationReservationRequest Request => new(1, 1, 1, 1, Policy.Revision, "app", "Example.Tests.Method", "current", new string('a', 40));
        public Fixture(int limit = 1)
        {
            Store = new SqliteRunStore(Path, new Clock());
            Policy = ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig { Enabled = true, MaxCallsPerAttempt = limit,
                Projects = new() { ["app"] = new() { Project = "App.csproj" }, ["lib"] = new() { Project = "Lib.csproj" } },
                AllowedDestinations = ["out/**"], ProtectedPaths = ["protected/**"], AllowedExtensions = [".txt"] });
        }
        public async Task Initialize()
        {
            await Store.InitializeAsync();
            await Sql("INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES (1,'text','run','body','hash','Running','2026'); INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task) VALUES (1,1,'implement','implement','model','Running','2026',1,1);");
            await Store.CaptureArtifactPolicyAsync(1, Policy);
        }
        public async Task<object?> Sql(string sql)
        {
            await using var connection = new SqliteConnection($"Data Source={Path}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = sql;
            return await command.ExecuteScalarAsync();
        }
        public async ValueTask DisposeAsync() { await Store.DisposeAsync(); SqliteConnection.ClearAllPools(); File.Delete(Path); }
    }

    [Fact]
    public async Task Grants_are_committed_distinct_ordered_and_bound()
    {
        await using var f = new Fixture(3); await f.Initialize();
        IGenerationReservationStore contract = f.Store;
        await f.Sql("INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES (10,'text','run','body','hash','Running','2026'); INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task) VALUES (40,10,'implement','implement','model','Running','2026',30,20)");
        await f.Store.CaptureArtifactPolicyAsync(10, f.Policy);
        var request = f.Request with { RunId = 10, TaskNumber = 20, Attempt = 30, ExecutionId = 40 };
        var results = new List<GenerationReservationResult>();
        foreach (var (mode, order) in new[] { ("current", 1), ("current", 2), ("baseline", 3) })
        {
            var result = await contract.ReserveGenerationAsync(request with { Mode = mode });
            Assert.NotNull(result.GenerationId);
            var row = await f.Sql($"SELECT id||'|'||run_id||'|'||task_number||'|'||attempt||'|'||execution_id||'|'||policy_revision||'|'||project_alias||'|'||method||'|'||mode||'|'||task_parent||'|'||started_at FROM generation_reservations WHERE generation_id='{result.GenerationId}'");
            Assert.Equal($"{order}|10|20|30|40|{f.Policy.Revision}|app|Example.Tests.Method|{mode}|{new string('a', 40)}|2026-01-02T00:00:00.0000000+00:00", row);
            results.Add(result);
        }
        var first = results[0]; var second = results[1]; var third = results[2];
        Assert.Equal(3, results.Select(x => x.GenerationId).Distinct().Count());
        await using var reopened = new SqliteRunStore(f.Path, new Clock()); await reopened.InitializeAsync();
        Assert.Equal(3L, await f.Sql("SELECT count(*) FROM generation_reservations"));
        Assert.Equal($"{first.GenerationId}|{second.GenerationId}|{third.GenerationId}", await f.Sql("SELECT group_concat(generation_id, '|') FROM (SELECT generation_id FROM generation_reservations ORDER BY id)"));
    }

    [Theory]
    [InlineData("run")] [InlineData("task")] [InlineData("attempt")] [InlineData("missing")]
    [InlineData("finished")] [InlineData("stage")] [InlineData("role")] [InlineData("state")]
    [InlineData("revision")] [InlineData("alias")] [InlineData("method")] [InlineData("mode")] [InlineData("parent")]
    public async Task Denials_do_not_debit(string kind)
    {
        await using var f = new Fixture(); await f.Initialize();
        if (kind == "run")
        {
            await f.Sql("INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES (2,'text','run','body','hash','Running','2026')");
            await f.Store.CaptureArtifactPolicyAsync(2, f.Policy);
        }
        var r = f.Request;
        r = kind switch {
            "run" => r with { RunId = 2 }, "task" => r with { TaskNumber = 2 }, "attempt" => r with { Attempt = 2 },
            "missing" => r with { ExecutionId = 99 }, "revision" => r with { PolicyRevision = "wrong" },
            "alias" => r with { ProjectAlias = "APP" }, "method" => r with { Method = "a.*" },
            "mode" => r with { Mode = "other" }, "parent" => r with { TaskParent = "main" }, _ => r };
        var update = kind switch { "finished" => "finished_at='2026'", "stage" => "stage='implement-repair'", "role" => "role='factory'", "state" => "state='Succeeded'", _ => null };
        if (update is not null) await f.Sql($"UPDATE executions SET {update} WHERE id=1");
        Assert.NotNull((await f.Store.ReserveGenerationAsync(r)).Denial);
        Assert.Equal(0L, await f.Sql("SELECT count(*) FROM generation_reservations"));
        if (update is not null) await f.Sql("UPDATE executions SET finished_at=NULL,stage='implement',role='implement',state='Running' WHERE id=1");
        Assert.NotNull((await f.Store.ReserveGenerationAsync(f.Request)).GenerationId);
    }

    [Fact]
    public async Task Last_reservation_survives_disposal_without_completion()
    {
        await using var f = new Fixture(); await f.Initialize();
        var result = await f.Store.ReserveGenerationAsync(f.Request);
        await f.Store.DisposeAsync();
        await using var reopened = new SqliteRunStore(f.Path, new Clock()); await reopened.InitializeAsync();
        Assert.Equal(1L, await f.Sql($"SELECT count(*) FROM generation_reservations WHERE generation_id='{result.GenerationId}' AND started_at IS NOT NULL AND finished_at IS NULL"));
        Assert.Equal(GenerationReservationDenial.BudgetExhausted, (await reopened.ReserveGenerationAsync(f.Request)).Denial);
        Assert.Equal(1L, await f.Sql("SELECT count(*) FROM generation_reservations"));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task Missing_or_disabled_capture_cannot_reserve(bool disabled)
    {
        await using var f = new Fixture(); await f.Initialize();
        await f.Sql("INSERT INTO runs(id,source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES (2,'text','run','body','hash','Running','2026'); INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task) VALUES (2,2,'implement','implement','model','Running','2026',1,1)");
        var revision = f.Policy.Revision;
        if (disabled)
        {
            var disabledPolicy = ArtifactPolicySnapshot.Capture(null);
            await f.Store.CaptureArtifactPolicyAsync(2, disabledPolicy);
            revision = disabledPolicy.Revision;
        }
        Assert.NotNull((await f.Store.ReserveGenerationAsync(f.Request with { RunId = 2, ExecutionId = 2, PolicyRevision = revision })).Denial);
        Assert.Equal(0L, await f.Sql("SELECT count(*) FROM generation_reservations"));
        Assert.NotNull((await f.Store.ReserveGenerationAsync(f.Request)).GenerationId);
    }

    [Fact]
    public async Task Competing_stores_share_owner_budget_and_reopen_incomplete()
    {
        await using var f = new Fixture(2); await f.Initialize();
        await f.Sql("INSERT INTO executions(id,run_id,stage,role,model,state,started_at,attempt,task) VALUES (2,1,'implement','implement','model','Running','2026',1,1),(3,1,'implement','implement','model','Running','2026',1,2),(4,1,'implement','implement','model','Running','2026',2,1)");
        Assert.NotNull((await f.Store.ReserveGenerationAsync(f.Request)).GenerationId);
        var clock = new BlockingClock();
        await using var firstStore = new SqliteRunStore(f.Path, clock);
        await using var other = new SqliteRunStore(f.Path, new Clock());
        var firstCall = firstStore.ReserveGenerationAsync(f.Request);
        Task<GenerationReservationResult>? secondCall = null;
        try
        {
            // Now() is reached after the budget check, while the first write transaction is held.
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            other.GenerationTransactionContended = () => contended.TrySetResult();
            secondCall = other.ReserveGenerationAsync(f.Request with { ExecutionId = 2, ProjectAlias = "lib", Mode = "baseline" });
            // The contender has actually encountered SQLITE_BUSY before the first transaction is released.
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { clock.Release.Set(); }
        var race = await Task.WhenAll(firstCall, secondCall!);
        var winner = Assert.Single(race, x => x.GenerationId is not null);
        Assert.Single(race, x => x.Denial == GenerationReservationDenial.BudgetExhausted);
        Assert.Equal(1L, await f.Sql($"SELECT count(*) FROM generation_reservations WHERE generation_id='{winner.GenerationId}'"));
        Assert.Equal(2L, await f.Sql("SELECT count(*) FROM generation_reservations"));
        await using var reopened = new SqliteRunStore(f.Path, new Clock()); await reopened.InitializeAsync();
        Assert.Equal(2L, await f.Sql("SELECT count(*) FROM generation_reservations WHERE started_at IS NOT NULL AND finished_at IS NULL"));
        Assert.Equal(GenerationReservationDenial.BudgetExhausted, (await reopened.ReserveGenerationAsync(f.Request with { ExecutionId = 2, Method = "Other.Test", TaskParent = new string('b', 40) })).Denial);
        Assert.NotNull((await reopened.ReserveGenerationAsync(f.Request with { TaskNumber = 2, ExecutionId = 3 })).GenerationId);
        Assert.NotNull((await reopened.ReserveGenerationAsync(f.Request with { Attempt = 2, ExecutionId = 4 })).GenerationId);
    }
}
