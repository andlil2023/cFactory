using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public sealed partial class ArtifactPolicyPreflightTests
{
    [Fact]
    public async Task Upgrade_lazily_captures_baseline_without_rewriting_history()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-artifact-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var rules = Path.Combine(root, "rules");
        Directory.CreateDirectory(rules);
        var db = Path.Combine(root, "runs.db");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var workspaces = new FakeWorkspaceProvider();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(false, "legacy attempt", 0, 0),
            new AgentResult(false, "native attempt", 0, 0), new AgentResult(true, null, 0, 0));
        var observations = new List<Observation>();
        var policy = new ArtifactGenerationConfig { Enabled = true, Projects = new() { ["app"] = new() { Project = "app.csproj" } },
            AllowedDestinations = ["output/**"], AllowedExtensions = [".txt"], ProtectedPaths = ["old/**"], MaxFiles = 3 };
        var config = new FactoryConfig { MaxActiveRuns = 1, MaxAttempts = 1, MaxReplans = 0,
            Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(root, "repo"), Review = false, Investigate = false, ArtifactGeneration = policy } } };
        try
        {
            Run legacy, untouched;
            var history = new List<(AgentExecution Execution, OutputEvent Output)>();
            await using (var seed = new SqliteRunStore(db, time))
            {
                await seed.InitializeAsync();
                legacy = await Seed("legacy");
                untouched = await Seed("untouched");
                await using var connection = Open();
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DROP TABLE artifact_policies; DROP TABLE artifact_policy_installation;";
                await command.ExecuteNonQueryAsync();

                async Task<Run> Seed(string title)
                {
                    var run = await seed.AddRunAsync("text", title, PbiSnapshot.Create(title + " work"), "r", config.Repos["r"].Path);
                    await seed.SetRunStateAsync(run.Id, RunState.Running);
                    var execution = await seed.AddExecutionAsync(run.Id, "historical-stage", "factory", title);
                    var output = await seed.AppendOutputAsync(execution.Id, "system", title + " historical output");
                    execution = await seed.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
                    history.Add((execution, output));
                    await seed.SetRunStateAsync(run.Id, RunState.Failed, "historical failure");
                    return run;
                }
            }

            time.Advance(TimeSpan.FromDays(1));
            long nativeId;
            string legacyWorktree;
            await using (var store = new SqliteRunStore(db, time))
            {
                await store.InitializeAsync();
                await store.InitializeAsync();
                var native = await store.AddRunAsync("text", "native", PbiSnapshot.Create("native work"), "r", config.Repos["r"].Path);
                nativeId = native.Id;
                await store.SetRunStateAsync(nativeId, RunState.Running);
                await store.SetRunStateAsync(nativeId, RunState.Failed, "awaiting fixture retry");
                await store.InitializeAsync();
                Assert.Null(await store.GetArtifactPolicyAsync(legacy.Id));
                Assert.Null(await store.GetArtifactPolicyAsync(untouched.Id));
                Assert.Null(await store.GetArtifactPolicyAsync(nativeId));
                await AssertHistory(store);

                time.Advance(TimeSpan.FromDays(1));
                var legacyTime = time.GetUtcNow();
                await Attempt(store, legacy.Id, RunState.Failed);
                var legacyObservation = Assert.Single(observations);
                Assert.Equal(legacyTime, legacyObservation.Context.CapturedArtifactPolicy!.CapturedAt);
                Assert.Equal(ArtifactPolicyOrigin.PostUpgradeBaseline, legacyObservation.Context.CapturedArtifactPolicy.Origin);
                legacyWorktree = Assert.IsType<string>((await store.GetRunAsync(legacy.Id))!.WorktreePath);
                time.Advance(TimeSpan.FromDays(1));
                var nativeTime = time.GetUtcNow();
                await Attempt(store, nativeId, RunState.Failed);
                Assert.Equal(2, observations.Count);
                var nativeCapture = observations[1].Context.CapturedArtifactPolicy!;
                Assert.Equal(ArtifactPolicyOrigin.Native, nativeCapture.Origin);
                Assert.Equal(nativeTime, nativeCapture.CapturedAt);
                Assert.Equal(legacyObservation.ArtifactRevision, observations[1].ArtifactRevision);
                await AssertHistory(store, allowLegacyAttempts: true);
            }

            Directory.CreateDirectory(legacyWorktree);
            config.Repos["r"] = config.Repos["r"] with { ArtifactGeneration = policy with { ProtectedPaths = ["new/**"], MaxFiles = 7 } };
            time.Advance(TimeSpan.FromDays(1));
            await using (var reopened = new SqliteRunStore(db, time))
            {
                await reopened.InitializeAsync();
                var old = (await reopened.GetArtifactPolicyAsync(legacy.Id))!;
                var current = (await reopened.GetArtifactPolicyAsync(nativeId))!;
                Assert.Null(await reopened.GetArtifactPolicyAsync(untouched.Id));
                Assert.Equal(ArtifactPolicyOrigin.PostUpgradeBaseline, old.Origin);
                Assert.Equal(new DateTimeOffset(2026, 1, 3, 0, 0, 0, TimeSpan.Zero), old.CapturedAt);
                Assert.Equal(ArtifactPolicyOrigin.Native, current.Origin);
                Assert.Equal(new DateTimeOffset(2026, 1, 4, 0, 0, 0, TimeSpan.Zero), current.CapturedAt);
                Assert.Equal(old.Policy.Payload, current.Policy.Payload);
                Assert.Equal(observations[0].ArtifactRevision, old.Policy.Revision);
                Assert.Equal(observations[1].ArtifactRevision, current.Policy.Revision);
                await Attempt(reopened, legacy.Id, RunState.Succeeded);
                Assert.Equal(3, observations.Count);
                Assert.Equal(observations[0].ArtifactRow, observations[2].ArtifactRow);
                Assert.Equal(old.Origin, observations[2].Context.CapturedArtifactPolicy!.Origin);
                Assert.Equal(old.CapturedAt, observations[2].Context.CapturedArtifactPolicy!.CapturedAt);
                Assert.Equal(old.Policy.Payload, (await reopened.GetArtifactPolicyAsync(legacy.Id))!.Policy.Payload);
                Assert.Null(await reopened.GetArtifactPolicyAsync(untouched.Id));
                await AssertHistory(reopened, allowLegacyAttempts: true);
            }

            async Task AssertHistory(SqliteRunStore store, bool allowLegacyAttempts = false)
            {
                foreach (var (execution, output) in history)
                {
                    var executions = await store.ListExecutionsAsync(execution.RunId);
                    if (allowLegacyAttempts && execution.RunId == legacy.Id)
                        Assert.Equal(execution, Assert.Single(executions, e => e.Id == execution.Id));
                    else
                        Assert.Equal(execution, Assert.Single(executions));
                    Assert.Equal(output, Assert.Single(await store.ListOutputAsync(execution.Id)));
                }
            }
            async Task Attempt(SqliteRunStore store, long id, RunState expected)
            {
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var selector = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(), new RulesLocation(rules, true));
                var scheduler = new RunScheduler(store, runner, new ObservingPipeline(selector, db, observations), workspaces, config, notifier, root, passRetryDelay: TimeSpan.Zero);
                Assert.NotNull(await scheduler.RetryAsync(id, null));
                using var stop = new CancellationTokenSource();
                var loop = scheduler.RunLoopAsync(stop.Token);
                try { await notifier.WaitForRunStateAsync(id, expected); }
                finally { stop.Cancel(); await loop.WaitAsync(TimeSpan.FromSeconds(10)); }
            }
            SqliteConnection Open() => new(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
