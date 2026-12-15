using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class ArtifactPolicyStoreTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class PausingClock(DateTimeOffset now) : TimeProvider
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ManualResetEventSlim Release = new(false);
        public override DateTimeOffset GetUtcNow()
        {
            Entered.TrySetResult();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Capture was not released.");
            return now;
        }
    }

    private static ArtifactGenerationConfig Config(string target) => new()
    {
        Enabled = true,
        Projects = new() { ["app"] = new() { Project = target, BaselineInputs = ["input/**"] } },
        AllowedDestinations = ["output/**"], ProtectedPaths = ["protected/**"], AllowedExtensions = [".txt"]
    };

    [Fact]
    public void Capture_copies_collections_and_disabled_inputs_have_no_grants()
    {
        var input = Config("One.csproj");
        var snapshot = ArtifactPolicySnapshot.Capture(input);
        input.Projects!["app"].BaselineInputs!.Clear();
        input.AllowedDestinations!.Clear();
        Assert.Equal(ArtifactPathDecision.Match, snapshot.EvaluateOutput("output/a.txt"));
        Assert.Equal(ArtifactPathDecision.Match, snapshot.EvaluateBaseline("app", "input/a.txt"));
        Assert.Equal(ArtifactPathDecision.NoMatch, snapshot.EvaluateBaseline("other", "input/a.txt"));
        Assert.Equal(ArtifactPathDecision.Match, snapshot.EvaluateProtection("protected/a.txt"));
        Assert.Equal(ArtifactPathDecision.InvalidInput, snapshot.EvaluateOutput("../a.txt"));
        var disabled = ArtifactPolicySnapshot.Capture(input with { Enabled = false, MaxFiles = -1 });
        Assert.Equal(ArtifactPolicySnapshot.Capture(null).Revision, disabled.Revision);
        Assert.Equal(ArtifactPathDecision.NoMatch, disabled.EvaluateBaseline("app", "input/a.txt"));
        Assert.Equal(ArtifactPathDecision.NoMatch, disabled.EvaluateOutput("output/a.txt"));
    }

    private const string AddRun = "INSERT INTO runs (source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES ('text','run','body','hash','Succeeded','2025-01-01');";
    private static async Task Sql(string path, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={path}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    [Fact]
    public async Task Reopened_capture_preserves_values_decisions_and_input_isolation()
    {
        var path = Path.GetTempFileName();
        try
        {
            var input = Config("One.csproj") with { Projects = new() {
                ["app"] = new() { Project = "One.csproj", BaselineInputs = ["input/**"] },
                ["lib"] = new() { Project = "Lib.csproj", BaselineInputs = ["lib/**"] } },
                AllowedExtensions = [".verified.txt"], MaxCallsPerAttempt = 4, TimeoutSeconds = 121,
                MaxFiles = 33, MaxFileBytes = 100, MaxGenerationBytes = 200, MaxRunBytes = 300 };
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync(); await Sql(path, AddRun);
                IArtifactPolicyStore contract = store;
                await contract.CaptureArtifactPolicyAsync(1, ArtifactPolicySnapshot.Capture(input));
                input.Projects!["app"].BaselineInputs!.Clear(); input.Projects.Clear();
                input.AllowedDestinations!.Clear(); input.ProtectedPaths!.Clear(); input.AllowedExtensions!.Clear();
            }
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            IArtifactPolicyStore reader = reopened;
            var policy = (await reader.GetArtifactPolicyAsync(1))!.Policy;
            var settings = policy.Settings;
            Assert.True(settings.Enabled);
            Assert.Equal("One.csproj", settings.Projects!["app"].Project);
            Assert.Equal("Lib.csproj", settings.Projects["lib"].Project);
            Assert.Equal(new[] { "input/**" }, settings.Projects["app"].BaselineInputs);
            Assert.Equal(new[] { "lib/**" }, settings.Projects["lib"].BaselineInputs);
            Assert.Equal(new[] { "output/**" }, settings.AllowedDestinations);
            Assert.Equal(new[] { "protected/**" }, settings.ProtectedPaths);
            Assert.Equal(new[] { ".VERIFIED.TXT" }, settings.AllowedExtensions);
            Assert.Equal((4, 121, 33, 100L, 200L, 300L), (settings.MaxCallsPerAttempt, settings.TimeoutSeconds, settings.MaxFiles, settings.MaxFileBytes, settings.MaxGenerationBytes, settings.MaxRunBytes));
            Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateOutput("output/a.verified.txt"));
            Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateOutput("output/a.txt"));
            Assert.Equal(ArtifactPathDecision.InvalidInput, policy.EvaluateOutput("../a.verified.txt"));
            Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateBaseline("app", "input/a"));
            Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateBaseline("lib", "input/a"));
            Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateBaseline("APP", "input/a"));
            Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateProtection("protected/a"));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Theory]
    [InlineData("format_version", "99")]
    [InlineData("payload", "'{}'")]
    [InlineData("revision", "'bad'")]
    public async Task Corrupt_capture_is_rejected(string column, string value)
    {
        var path = Path.GetTempFileName();
        try
        {
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            { await store.InitializeAsync(); await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(1, ArtifactPolicySnapshot.Capture(Config("One.csproj"))); }
            await Sql(path, $"UPDATE artifact_policies SET {column}={value}");
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.GetArtifactPolicyAsync(1));
            await Assert.ThrowsAsync<InvalidDataException>(() => reopened.CaptureArtifactPolicyAsync(1, ArtifactPolicySnapshot.Capture(null)));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Disabled_declarations_remain_inert_after_reopen()
    {
        var path = Path.GetTempFileName();
        try
        {
            ArtifactGenerationConfig?[] inputs = [null, new(), Config("One.csproj") with { Enabled = false, MaxFiles = -1 }, new() { Projects = Config("One.csproj").Projects, AllowedDestinations = ["output/**"], AllowedExtensions = [".txt"] }];
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                for (int i = 0; i < inputs.Length; i++) { await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(i + 1, ArtifactPolicySnapshot.Capture(inputs[i])); }
            }
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            for (int i = 0; i < inputs.Length; i++)
            {
                var policy = (await reopened.GetArtifactPolicyAsync(i + 1))!.Policy;
                Assert.False(policy.Settings.Enabled);
                Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateOutput("output/a.txt"));
                Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateBaseline("app", "input/a"));
                Assert.Equal(ArtifactPathDecision.NoMatch, policy.EvaluateProtection("protected/a"));
            }
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Unicode_glob_case_folding_preserves_decisions_and_identity()
    {
        var path = Path.GetTempFileName();
        try
        {
            var sigma = Config("One.csproj") with { AllowedDestinations = ["ς/**"] };
            var k = Config("One.csproj") with { AllowedDestinations = ["k/**"] };
            var kelvin = k with { AllowedDestinations = ["K/**"] };
            var deseret = Config("One.csproj") with { AllowedDestinations = ["\U00010400/**"] };
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var inputs = new[] { sigma, k, kelvin, deseret };
                for (int i = 0; i < inputs.Length; i++) { await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(i + 1, ArtifactPolicySnapshot.Capture(inputs[i])); }
            }
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            var restored = (await reopened.GetArtifactPolicyAsync(1))!.Policy;
            Assert.Equal(ArtifactPathPolicy.EvaluateOutput(sigma, "σ/result.txt"), restored.EvaluateOutput("σ/result.txt"));
            Assert.Equal(ArtifactPathDecision.NoMatch, restored.EvaluateOutput("σ/result.txt"));
            Assert.Equal((await reopened.GetArtifactPolicyAsync(2))!.Policy.Revision, (await reopened.GetArtifactPolicyAsync(3))!.Policy.Revision);
            var restoredDeseret = (await reopened.GetArtifactPolicyAsync(4))!.Policy;
            foreach (var candidate in new[] { "\U00010400/result.txt", "\U00010428/result.txt" })
                Assert.Equal(ArtifactPathPolicy.EvaluateOutput(deseret, candidate), restoredDeseret.EvaluateOutput(candidate));
            Assert.Equal(ArtifactPathDecision.Match, restoredDeseret.EvaluateOutput("\U00010400/result.txt"));
            Assert.Equal(ArtifactPathDecision.NoMatch, restoredDeseret.EvaluateOutput("\U00010428/result.txt"));
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Revisions_identify_effective_content_across_runs()
    {
        var path = Path.GetTempFileName();
        try
        {
            var baseline = Config("One.csproj");
            var equivalent = baseline with { AllowedDestinations = ["OUTPUT/**", "output/**"], AllowedExtensions = [".TXT", ".txt"], ProtectedPaths = ["PROTECTED/**"], Projects = new() { ["app"] = new() { Project = "One.csproj", BaselineInputs = ["INPUT/**", "input/**"] } } };
            var variants = new[] { equivalent, baseline with { Enabled = false },
                baseline with { Projects = new() { ["App"] = baseline.Projects!["app"] } },
                Config("one.csproj"), baseline with { Projects = new() { ["app"] = new() { Project = "One.csproj", BaselineInputs = ["other/**"] } } },
                baseline with { AllowedDestinations = ["other/**"] }, baseline with { ProtectedPaths = ["other/**"] }, baseline with { AllowedExtensions = [".md"] },
                baseline with { MaxCallsPerAttempt = 4 }, baseline with { TimeoutSeconds = 121 }, baseline with { MaxFiles = 33 },
                baseline with { MaxFileBytes = 2097153 }, baseline with { MaxGenerationBytes = 8388609 }, baseline with { MaxRunBytes = 67108865 } };
            var ordered = baseline with { Projects = new() {
                ["app"] = new() { Project = "One.csproj", BaselineInputs = ["a/**", "b/**"] },
                ["lib"] = new() { Project = "Lib.csproj", BaselineInputs = ["c/**", "d/**"] } },
                AllowedDestinations = ["a/**", "b/**"], ProtectedPaths = ["c/**", "d/**"], AllowedExtensions = [".txt", ".md"] };
            var reversed = ordered with { Projects = new() {
                ["lib"] = new() { Project = "Lib.csproj", BaselineInputs = ["d/**", "c/**"] },
                ["app"] = new() { Project = "One.csproj", BaselineInputs = ["b/**", "a/**"] } },
                AllowedDestinations = ["b/**", "a/**"], ProtectedPaths = ["d/**", "c/**"], AllowedExtensions = [".md", ".txt"] };
            var reassigned = ordered with { Projects = new() {
                ["app"] = new() { Project = "One.csproj", BaselineInputs = ["c/**", "d/**"] },
                ["lib"] = new() { Project = "Lib.csproj", BaselineInputs = ["a/**", "b/**"] } } };
            var nullBaselines = baseline with { Projects = new() {
                ["app"] = new() { Project = "One.csproj", BaselineInputs = null } } };
            var emptyBaselines = baseline with { Projects = new() {
                ["app"] = new() { Project = "One.csproj", BaselineInputs = [] } } };
            var explicitDefaults = baseline with { MaxCallsPerAttempt = 3, TimeoutSeconds = 120, MaxFiles = 32,
                MaxFileBytes = 2097152, MaxGenerationBytes = 8388608, MaxRunBytes = 67108864 };
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                for (int i = 0; i <= variants.Length; i++)
                { await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(i + 1, ArtifactPolicySnapshot.Capture(i == 0 ? baseline : variants[i - 1])); }
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 2, ArtifactPolicySnapshot.Capture(ordered));
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 3, ArtifactPolicySnapshot.Capture(reversed));
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 4, ArtifactPolicySnapshot.Capture(reassigned));
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 5, ArtifactPolicySnapshot.Capture(nullBaselines));
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 6, ArtifactPolicySnapshot.Capture(emptyBaselines));
                await Sql(path, AddRun); await store.CaptureArtifactPolicyAsync(variants.Length + 7, ArtifactPolicySnapshot.Capture(explicitDefaults));
            }
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            var revision = (await reopened.GetArtifactPolicyAsync(1))!.Policy.Revision;
            Assert.Equal(revision, (await reopened.GetArtifactPolicyAsync(2))!.Policy.Revision);
            for (int i = 3; i <= variants.Length + 1; i++) Assert.NotEqual(revision, (await reopened.GetArtifactPolicyAsync(i))!.Policy.Revision);
            var orderedRevision = (await reopened.GetArtifactPolicyAsync(variants.Length + 2))!.Policy.Revision;
            Assert.Equal(orderedRevision, (await reopened.GetArtifactPolicyAsync(variants.Length + 3))!.Policy.Revision);
            Assert.NotEqual(orderedRevision, (await reopened.GetArtifactPolicyAsync(variants.Length + 4))!.Policy.Revision);
            Assert.Equal((await reopened.GetArtifactPolicyAsync(variants.Length + 5))!.Policy.Revision,
                (await reopened.GetArtifactPolicyAsync(variants.Length + 6))!.Policy.Revision);
            Assert.Equal(revision, (await reopened.GetArtifactPolicyAsync(variants.Length + 7))!.Policy.Revision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Legacy_and_native_captures_keep_origin_and_time_out_of_revision()
    {
        var path = Path.GetTempFileName();
        var first = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var second = first.AddDays(1);
        try
        {
            await using (var setup = new SqliteRunStore(path, TimeProvider.System)) await setup.InitializeAsync();
            await Sql(path, "DROP TABLE artifact_policies; DROP TABLE artifact_policy_installation;" + AddRun);
            await using (var oldStore = new SqliteRunStore(path, new Clock(first)))
            {
                await oldStore.InitializeAsync(); await Sql(path, AddRun);
                await oldStore.CaptureArtifactPolicyAsync(1, ArtifactPolicySnapshot.Capture(Config("One.csproj")));
            }
            await using (var newStore = new SqliteRunStore(path, new Clock(second)))
                await newStore.CaptureArtifactPolicyAsync(2, ArtifactPolicySnapshot.Capture(Config("One.csproj")));
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            var old = (await reopened.GetArtifactPolicyAsync(1))!; var current = (await reopened.GetArtifactPolicyAsync(2))!;
            Assert.Equal(ArtifactPolicyOrigin.PostUpgradeBaseline, old.Origin); Assert.Equal(first, old.CapturedAt);
            Assert.Equal(ArtifactPolicyOrigin.Native, current.Origin); Assert.Equal(second, current.CapturedAt);
            Assert.Equal(old.Policy.Revision, current.Policy.Revision);
        }
        finally { SqliteConnection.ClearAllPools(); File.Delete(path); }
    }

    [Fact]
    public async Task Competing_stores_return_and_reopen_the_complete_first_capture()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        var firstTime = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var secondTime = firstTime.AddDays(1);
        try
        {
            var clock = new PausingClock(firstTime);
            await using var a = new SqliteRunStore(path, clock);
            await using var b = new SqliteRunStore(path, new Clock(secondTime));
            await a.InitializeAsync();
            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO runs (source,title,snapshot_text,snapshot_sha256,state,created_at) VALUES ('text','run','body','hash','Succeeded','2025-01-01')";
                await cmd.ExecuteNonQueryAsync();
            }
            var one = ArtifactPolicySnapshot.Capture(Config("One.csproj"));
            var two = ArtifactPolicySnapshot.Capture(Config("Two.csproj"));
            var firstWriter = Task.Run(() => a.CaptureArtifactPolicyAsync(1, one));
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            b.ArtifactTransactionContended = () => contended.TrySetResult();
            var secondWriter = Task.Run(() => b.CaptureArtifactPolicyAsync(1, two));
            try { await contended.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            finally { clock.Release.Set(); }
            var results = await Task.WhenAll(firstWriter, secondWriter).WaitAsync(TimeSpan.FromSeconds(30));
            var winner = results[0];
            Assert.Equal(ArtifactPolicyOrigin.Native, winner.Origin);
            Assert.True((winner.Policy.Payload == one.Payload && winner.CapturedAt == firstTime) ||
                        (winner.Policy.Payload == two.Payload && winner.CapturedAt == secondTime));
            void Same(ArtifactPolicyCapture actual)
            {
                Assert.Equal(winner.Policy.Version, actual.Policy.Version);
                Assert.Equal(winner.Policy.Payload, actual.Policy.Payload);
                Assert.Equal(winner.Policy.Revision, actual.Policy.Revision);
                Assert.Equal(winner.Origin, actual.Origin);
                Assert.Equal(winner.CapturedAt, actual.CapturedAt);
            }
            Same(results[1]);
            Same(await a.CaptureArtifactPolicyAsync(1, ArtifactPolicySnapshot.Capture(null)));
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            Same((await reopened.GetArtifactPolicyAsync(1))!);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
