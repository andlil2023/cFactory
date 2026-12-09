using System.Globalization;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    // Run the real SQLite-backed scheduler here so the configured core-tests check exercises the upgrade.
    [Fact]
    public async Task Upgrade_preserves_rule_files_and_retry_captures_a_new_baseline_without_rewriting_history()
    {
        const string previousBody = "Historical guidance.";
        const string baselineBody = "Guidance at the first post-upgrade load.";
        const string laterBody = "Guidance edited after capture.";
        const string repoBody = "Repository-specific guidance.";
        const string header = "---\nkind: coding\n---\n";
        using var rules = new TempRules(("general.md", header + previousBody),
            ("repo.md", "---\nkind: coding\nrepos: [r]\n---\n" + repoBody));
        var root = Path.GetDirectoryName(rules.Folder)!;
        var db = Path.Combine(root, "runs.db");
        var general = Path.Combine(rules.Folder, "general.md");
        var repoPath = Path.Combine(root, "repo");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        SqliteConnection OpenRaw() => new(new SqliteConnectionStringBuilder { DataSource = db, Pooling = false }.ToString());

        Run failed;
        Run queued;
        AgentExecution oldLoad;
        OutputEvent oldOutput;
        await using (var seed = new SqliteRunStore(db, time))
        {
            await seed.InitializeAsync();
            failed = await seed.AddRunAsync("text", "Old failed run", PbiSnapshot.Create("Old work"), "r", repoPath);
            await seed.SetRunStateAsync(failed.Id, RunState.Running);
            oldLoad = await seed.AddExecutionAsync(failed.Id, "load-rules", "factory", "");
            oldOutput = await seed.AppendOutputAsync(oldLoad.Id, "system", "rule general (coding, must)");
            oldLoad = await seed.FinishExecutionAsync(oldLoad.Id, ExecutionState.Succeeded, 0, 0, null);
            await seed.SetRunStateAsync(failed.Id, RunState.Failed, "Historical failure");
            queued = await seed.AddRunAsync("text", "Old queued run", PbiSnapshot.Create("Queued work"), "r", repoPath);

            // Restore the pre-feature schema while retaining the legacy runs and execution history.
            await using var conn = OpenRaw();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE rule_snapshots; DROP TABLE rule_snapshot_installation;";
            await cmd.ExecuteNonQueryAsync();
        }

        await File.WriteAllTextAsync(general, header + baselineBody);
        var filesBeforeUpgrade = RuleFiles(rules.Folder);
        time.Advance(TimeSpan.FromDays(1));
        await using var store = new SqliteRunStore(db, time);
        await store.InitializeAsync();
        Assert.Null(await store.GetRuleSnapshotAsync(failed.Id));
        Assert.Null(await store.GetRuleSnapshotAsync(queued.Id));
        Assert.Equal(filesBeforeUpgrade, RuleFiles(rules.Folder));
        await AssertOldHistoryAsync();

        var config = new FactoryConfig
        {
            MaxActiveRuns = 1,
            MaxAttempts = 1,
            MaxReplans = 0,
            Repos = new() { ["r"] = new RepoConfig { Path = repoPath, Review = false, Investigate = false } },
        };
        var runner = new FakeAgentRunner();
        runner.Script(Ok, Ok, new AgentResult(false, "Fixture failure after capture", 0, 0), Ok);
        var workspaces = new FakeWorkspaceProvider();
        var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
        var pipeline = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(),
            new RulesLocation(rules.Folder, true));
        var scheduler = new RunScheduler(store, runner, pipeline, workspaces, config, notifier, root, passRetryDelay: TimeSpan.Zero);
        var native = await scheduler.SubmitAsync("text", "New run", "New work", "r");
        await store.InitializeAsync(); // Reinitializing must not move the boundary past this native run.
        time.Advance(TimeSpan.FromDays(1));
        var capturedAt = time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
        using var stop = new CancellationTokenSource();
        var loop = scheduler.RunLoopAsync(stop.Token);
        try
        {
            await notifier.WaitForRunStateAsync(queued.Id, RunState.Succeeded);
            await notifier.WaitForRunStateAsync(native.Id, RunState.Succeeded);
            Assert.Equal(2, runner.Requests.Count);
            var queuedCapture = await ReadCaptureAsync(queued.Id);
            var nativeCapture = await ReadCaptureAsync(native.Id);
            Assert.Equal("post-upgrade-configured-folder", queuedCapture.Source);
            Assert.Equal("configured-folder", nativeCapture.Source);
            Assert.Equal(nativeCapture.Revision, queuedCapture.Revision);

            Assert.NotNull(await scheduler.RetryAsync(failed.Id, null));
            await notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
            var request = Assert.Single(runner.Requests.Skip(2));
            var capture = await ReadCaptureAsync(failed.Id);
            Assert.Equal("post-upgrade-configured-folder", capture.Source);
            Assert.Equal(capturedAt, capture.CapturedAt);
            Assert.Equal(queuedCapture.Revision, capture.Revision);
            var definitions = RuleSnapshot.Restore(capture.Payload, capture.Revision).Definitions;
            Assert.Equal(baselineBody, Assert.Single(definitions.Rules, r => r.Id == "general").Text);
            AssertBaselineRequest(request, definitions);
            Assert.Equal(filesBeforeUpgrade, RuleFiles(rules.Folder));

            await File.WriteAllTextAsync(general, header + laterBody);
            var filesAfterEdit = RuleFiles(rules.Folder);
            time.Advance(TimeSpan.FromDays(1));
            Directory.CreateDirectory(request.WorkingDirectory); // The fake workspace provider doesn't create it.
            Assert.NotNull(await scheduler.RetryAsync(failed.Id, null));
            await notifier.WaitForRunStateAsync(failed.Id, RunState.Succeeded);
            AssertBaselineRequest(Assert.Single(runner.Requests.Skip(3)), definitions);
            Assert.Equal(capture, await ReadCaptureAsync(failed.Id));
            Assert.Equal(filesAfterEdit, RuleFiles(rules.Folder));
            await AssertOldHistoryAsync();
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(TimeSpan.FromSeconds(10));
        }

        void AssertBaselineRequest(AgentRequest request, RuleSet definitions)
        {
            Assert.Equal("implement", request.Role);
            Assert.Contains(RulePrompt.Block(definitions.Rules), request.Prompt);
            Assert.Contains(repoBody, request.Prompt);
            Assert.DoesNotContain(previousBody, request.Prompt);
            Assert.DoesNotContain(laterBody, request.Prompt);
        }

        async Task AssertOldHistoryAsync()
        {
            Assert.Equal(oldLoad, Assert.Single(await store.ListExecutionsAsync(failed.Id), e => e.Id == oldLoad.Id));
            Assert.Equal(oldOutput, Assert.Single(await store.ListOutputAsync(oldLoad.Id)));
        }

        async Task<(string Source, string CapturedAt, string Revision, string Payload)> ReadCaptureAsync(long runId)
        {
            await using var conn = OpenRaw();
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source, captured_at, revision, payload FROM rule_snapshots WHERE run_id = $id";
            cmd.Parameters.AddWithValue("$id", runId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3));
        }
    }

    private static (string Name, string Bytes)[] RuleFiles(string folder) =>
        Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
            .Select(path => (Name: Path.GetRelativePath(folder, path), Bytes: Convert.ToHexString(File.ReadAllBytes(path))))
            .OrderBy(file => file.Name, StringComparer.Ordinal).ToArray();
}
