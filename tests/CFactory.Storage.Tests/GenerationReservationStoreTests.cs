using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class GenerationReservationStoreTests
{
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    private sealed class ContractTypeAttribute(Type type) : Attribute
    {
        public Type Type { get; } = type;
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-01-02T00:00:00Z");
    }

    private sealed class MutableClock(string time) : TimeProvider
    {
        public DateTimeOffset Time { get; set; } = DateTimeOffset.Parse(time);
        public override DateTimeOffset GetUtcNow() => Time;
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

    [Fact]
    [ContractType(typeof(GenerationReservationRequest))]
    [ContractType(typeof(GenerationCompletion))]
    public void Write_contracts_expose_only_defined_metadata_members()
    {
        static void Check(Type type, (string Name, Type Type)[] expected)
        {
            var properties = type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Select(p => (p.Name, p.PropertyType)).OrderBy(p => p.Name).ToArray();
            Assert.Equal(expected.OrderBy(p => p.Name).ToArray(), properties);
            Assert.Empty(type.GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance));
            var constructors = type.GetConstructors();
            Assert.Single(constructors);
            Assert.Equal(expected.OrderBy(p => p.Name).ToArray(), constructors[0].GetParameters()
                .Select(p => (p.Name!, p.ParameterType)).OrderBy(p => p.Item1).ToArray());
        }

        Check(typeof(GenerationReservationRequest), [("RunId", typeof(long)), ("TaskNumber", typeof(int)),
            ("Attempt", typeof(int)), ("ExecutionId", typeof(long)), ("PolicyRevision", typeof(string)),
            ("ProjectAlias", typeof(string)), ("Method", typeof(string)), ("Mode", typeof(string)), ("TaskParent", typeof(string))]);
        Check(typeof(GenerationCompletion), [("GenerationId", typeof(string)), ("Outcome", typeof(GenerationOutcome)),
            ("Diagnostic", typeof(GenerationDiagnostic)), ("InputFingerprint", typeof(string)), ("InputHash", typeof(string)),
            ("MethodEvidence", typeof(GenerationMethodEvidence)), ("ManifestHash", typeof(string))]);
    }

    [Fact]
    public async Task Contradictory_diagnostic_is_rejected_without_completing_reservation()
    {
        await using var f = new Fixture(); await f.Initialize();
        var id = (await f.Store.ReserveGenerationAsync(f.Request)).GenerationId!;
        var completion = new GenerationCompletion(id, GenerationOutcome.Failed, GenerationDiagnostic.Sealed,
            new string('a', 64), new string('b', 64), GenerationMethodEvidence.NotAvailable, null);
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.CompleteGenerationAsync(completion));
        Assert.Equal(1L, await f.Sql("SELECT count(*) FROM generation_reservations WHERE finished_at IS NULL"));
        Assert.Equal(0L, await f.Sql("SELECT count(*) FROM generation_results"));
        Assert.True(await f.Store.CompleteGenerationAsync(completion with { Diagnostic = GenerationDiagnostic.GenerationFailed }));
    }

    [Fact]
    public async Task Completion_is_atomic_immutable_and_metadata_only()
    {
        await using var f = new Fixture(); await f.Initialize();
        var artifact = "synthetic-artifact-content";
        var environment = "synthetic-environment-secret";
        foreach (var invalid in new[] { f.Request with { Method = artifact }, f.Request with { ProjectAlias = environment },
                     f.Request with { TaskParent = artifact }, f.Request with { Mode = environment } })
        {
            Assert.NotNull((await f.Store.ReserveGenerationAsync(invalid)).Denial);
            Assert.Equal(0L, await f.Sql("SELECT count(*) FROM generation_reservations"));
        }
        var id = (await f.Store.ReserveGenerationAsync(f.Request)).GenerationId!;
        static string Hash(string s) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(s)));
        var first = new GenerationCompletion(id, GenerationOutcome.Failed, GenerationDiagnostic.GenerationFailed,
            Hash(artifact), Hash(environment), GenerationMethodEvidence.Invoked, Hash(artifact + environment));
        var other = new GenerationCompletion(id, GenerationOutcome.Sealed, GenerationDiagnostic.Sealed,
            Hash(environment + artifact), Hash(artifact + "other"), GenerationMethodEvidence.Completed, Hash(environment + "other"));
        var clock1 = new MutableClock("2026-02-01T00:00:00Z");
        var clock2 = new MutableClock("2026-03-01T00:00:00Z");
        await using var store1 = new SqliteRunStore(f.Path, clock1);
        await using var store2 = new SqliteRunStore(f.Path, clock2);
        var race = await Task.WhenAll(store1.CompleteGenerationAsync(first), store2.CompleteGenerationAsync(other));
        Assert.Single(race, x => x);
        var winner = race[0] ? first : other;
        var diagnostic = race[0] ? "Generation failed." : "Generation sealed.";
        var finished = race[0] ? "2026-02-01T00:00:00.0000000+00:00" : "2026-03-01T00:00:00.0000000+00:00";

        async Task AssertPhysical()
        {
            await using var connection = new SqliteConnection($"Data Source={f.Path}");
            await connection.OpenAsync();
            async Task Check(string table, object[] expected)
            {
                await using var command = connection.CreateCommand();
                command.CommandText = $"SELECT * FROM {table}";
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                var values = new object[reader.FieldCount];
                reader.GetValues(values);
                Assert.Equal(expected, values);
                foreach (var value in values)
                {
                    Assert.DoesNotContain(artifact, value.ToString()!);
                    Assert.DoesNotContain(environment, value.ToString()!);
                }
                Assert.False(await reader.ReadAsync());
            }
            await Check("generation_reservations", [1L, id, 1L, 1L, 1L, 1L, f.Policy.Revision, "app", "Example.Tests.Method", "current", new string('a', 40), "2026-01-02T00:00:00.0000000+00:00", finished]);
            await Check("generation_results", [id, winner.Outcome.ToString(), diagnostic, winner.InputFingerprint, winner.InputHash, winner.MethodEvidence.ToString(), winner.ManifestHash!]);
        }
        await AssertPhysical();
        clock1.Time = DateTimeOffset.Parse("2026-04-01T00:00:00Z");
        clock2.Time = clock1.Time;
        Assert.False(await store1.CompleteGenerationAsync(winner));
        await AssertPhysical();
        Assert.False(await store2.CompleteGenerationAsync(first with { GenerationId = new string('0', 32) }));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.CompleteGenerationAsync(first with { InputHash = artifact }));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.CompleteGenerationAsync(first with { ManifestHash = environment }));
        await Assert.ThrowsAsync<ArgumentException>(() => f.Store.CompleteGenerationAsync(first with { Diagnostic = (GenerationDiagnostic)999 }));
        await store1.DisposeAsync();
        await store2.DisposeAsync();
        await f.Store.DisposeAsync();
        await using var reopened = new SqliteRunStore(f.Path, new Clock()); await reopened.InitializeAsync();
        Assert.False(await reopened.CompleteGenerationAsync(race[0] ? other : first));
        Assert.Equal(GenerationReservationDenial.BudgetExhausted, (await reopened.ReserveGenerationAsync(f.Request)).Denial);
        await AssertPhysical();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(diagnostic) <= 256);
    }

    [Theory]
    [InlineData(GenerationOutcome.Failed, GenerationDiagnostic.GenerationFailed, "Generation failed.")]
    [InlineData(GenerationOutcome.Canceled, GenerationDiagnostic.Canceled, "Generation canceled.")]
    [InlineData(GenerationOutcome.Sealed, GenerationDiagnostic.Sealed, "Generation sealed.")]
    [InlineData(GenerationOutcome.Failed, GenerationDiagnostic.None, "No diagnostic.")]
    public async Task Completion_persists_each_outcome_and_bounded_factory_summary(GenerationOutcome outcome, GenerationDiagnostic code, string summary)
    {
        await using var f = new Fixture(); await f.Initialize();
        var id = (await f.Store.ReserveGenerationAsync(f.Request)).GenerationId!;
        var completion = new GenerationCompletion(id, outcome, code, new string('a', 64), new string('b', 64), GenerationMethodEvidence.NotAvailable, null);
        Assert.True(await f.Store.CompleteGenerationAsync(completion));
        await using var reopened = new SqliteRunStore(f.Path, new Clock()); await reopened.InitializeAsync();
        Assert.Equal($"{outcome}|{summary}|2026-01-02T00:00:00.0000000+00:00", await f.Sql("SELECT outcome||'|'||diagnostic||'|'||finished_at FROM generation_results JOIN generation_reservations USING(generation_id)"));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(summary) <= 256);
    }

    [Fact]
    public async Task Failed_insert_rolls_back_completion_and_can_be_retried()
    {
        await using var f = new Fixture(); await f.Initialize();
        var id = (await f.Store.ReserveGenerationAsync(f.Request)).GenerationId!;
        var completion = new GenerationCompletion(id, GenerationOutcome.Canceled, GenerationDiagnostic.Canceled, new string('a', 64), new string('b', 64), GenerationMethodEvidence.NotAvailable, null);
        await f.Sql("CREATE TRIGGER reject_result BEFORE INSERT ON generation_results BEGIN SELECT RAISE(ABORT, 'rejected'); END");
        await Assert.ThrowsAsync<SqliteException>(() => f.Store.CompleteGenerationAsync(completion));
        Assert.Equal(1L, await f.Sql("SELECT count(*) FROM generation_reservations WHERE finished_at IS NULL"));
        Assert.Equal(0L, await f.Sql("SELECT count(*) FROM generation_results"));
        await f.Sql("DROP TRIGGER reject_result");
        Assert.True(await f.Store.CompleteGenerationAsync(completion));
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
