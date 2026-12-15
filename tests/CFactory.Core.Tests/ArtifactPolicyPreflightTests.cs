using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed partial class ArtifactPolicyPreflightTests
{
    private sealed class RefusingArtifactStore : InMemoryRunStore, IArtifactPolicyStore
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Operations { get; } = new();

        Task<ArtifactPolicyCapture?> IArtifactPolicyStore.GetArtifactPolicyAsync(long runId)
        {
            Operations.Enqueue("read");
            throw new InvalidOperationException("Summary must not read artifact policy.");
        }

        Task<ArtifactPolicyCapture> IArtifactPolicyStore.CaptureArtifactPolicyAsync(long runId, ArtifactPolicySnapshot candidate)
        {
            Operations.Enqueue("capture");
            throw new InvalidOperationException("Summary must not capture artifact policy.");
        }
    }

    [Fact]
    public async Task Summary_completes_without_artifact_policy_operations()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-summary-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var store = new RefusingArtifactStore();
        var workspaces = new FakeWorkspaceProvider();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(true, null, 0, 0, "A short summary."));
        var config = new FactoryConfig { MaxActiveRuns = 1, MaxAttempts = 1 };
        var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
        var selector = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"),
            new FakeCommandRunner(), new RulesLocation(Path.Combine(root, "rules"), true));
        var scheduler = new RunScheduler(store, runner, selector, workspaces, config, notifier, root,
            passRetryDelay: TimeSpan.Zero);
        using var stop = new CancellationTokenSource();
        Task? loop = null;
        try
        {
            var run = await scheduler.SubmitAsync("text", "Summary", "A PBI to summarise");
            loop = scheduler.RunLoopAsync(stop.Token);
            await notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

            var request = Assert.Single(runner.Requests);
            Assert.Equal("summarise", request.Role);
            Assert.Contains("A PBI to summarise", request.Prompt);
            var execution = Assert.Single(await store.ListExecutionsAsync(run.Id));
            Assert.Equal("summarise", execution.Role);
            Assert.Equal(ExecutionState.Succeeded, execution.State);
            Assert.Empty(store.Operations);
        }
        finally
        {
            stop.Cancel();
            if (loop is not null) await loop.WaitAsync(TimeSpan.FromSeconds(10));
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    // Wrap the selected workspace step rather than replacing it: the observation is made after
    // real preflight and before any workspace operation, on every newly selected pipeline.
    private sealed class ObservingPipeline(IPipelineSelector inner, string database, List<Observation> observations) : IPipelineSelector
    {
        public IReadOnlyList<IStep> For(Run run)
        {
            var steps = inner.For(run).ToArray();
            Assert.Equal("load-rules", steps[0].Name);
            Assert.Equal("prepare-workspace", steps[1].Name);
            steps[1] = new ObservingWorkspace((IFactoryStep)steps[1], database, observations);
            return steps;
        }
    }

    private sealed record Observation(RunContext Context, string ContextRevision, string RowRevision, string Payload,
        string ArtifactRevision, string ArtifactRow);

    private sealed class ObservingWorkspace(IFactoryStep inner, string database, List<Observation> observations) : IFactoryStep
    {
        public string Name => inner.Name;

        public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            await connection.OpenAsync(ct);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT revision, payload FROM rule_snapshots WHERE run_id = $id";
            command.Parameters.AddWithValue("$id", context.Run.Id);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("Preflight did not commit a rule snapshot.");
            var ruleRevision = reader.GetString(0);
            var rulePayload = reader.GetString(1);
            await reader.DisposeAsync();
            command.CommandText = "SELECT format_version, revision, payload, source, captured_at FROM artifact_policies WHERE run_id = $id";
            await using var artifact = await command.ExecuteReaderAsync(ct);
            if (!await artifact.ReadAsync(ct)) throw new InvalidOperationException("Preflight did not commit an artifact policy.");
            var row = string.Join("|", Enumerable.Range(0, 5).Select(i => artifact.GetValue(i).ToString()));
            var capture = context.CapturedArtifactPolicy ?? throw new InvalidOperationException("Missing artifact context.");
            Assert.Equal(artifact.GetString(1), capture.Policy.Revision);
            Assert.Equal(artifact.GetString(2), capture.Policy.Payload);
            observations.Add(new Observation(context, RuleSnapshot.Capture(context.Rules).Revision, ruleRevision, rulePayload,
                capture.Policy.Revision, row));
            await artifact.DisposeAsync();
            return await inner.ExecuteAsync(context, write, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Isolated_captures_survive_resume_and_reopened_retry(bool enabled)
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-isolation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var rules = Path.Combine(root, "rules");
        Directory.CreateDirectory(rules);
        var database = Path.Combine(root, "runs.db");
        var workspaces = new FakeWorkspaceProvider();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(false, "A failed", 0, 0), new AgentResult(false, "B failed", 0, 0),
            new AgentResult(false, "limit", 0, 0, null, true, DateTimeOffset.UtcNow.AddHours(1)),
            new AgentResult(false, "A failed again", 0, 0), new AgentResult(true, null, 0, 0));
        var observations = new List<Observation>();
        ArtifactGenerationConfig Policy(string protection, int ceiling) => new() {
            Enabled = true, Projects = new() { ["app"] = new() { Project = "app.csproj" } },
            AllowedDestinations = ["output/**"], AllowedExtensions = [".txt"], ProtectedPaths = [protection], MaxFiles = ceiling };
        var original = enabled ? Policy("old/**", 3) : null;
        var changed = Policy("new/**", 7);
        var config = new FactoryConfig { MaxActiveRuns = 1, MaxAttempts = 1, MaxReplans = 0,
            Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(root, "repo"), Review = false, Investigate = false, ArtifactGeneration = original } } };
        try
        {
            long id;
            string worktree;
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifierA = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var schedulerA = CreateScheduler(store, notifierA);
                id = (await schedulerA.SubmitAsync("text", "A", "PBI", "r")).Id;
                using (var stopA = new CancellationTokenSource())
                {
                    var loopA = schedulerA.RunLoopAsync(stopA.Token);
                    try { await notifierA.WaitForRunStateAsync(id, RunState.Failed); }
                    finally { stopA.Cancel(); await loopA.WaitAsync(TimeSpan.FromSeconds(10)); }
                }
                var a = Assert.Single(observations);
                Assert.Equal(ArtifactPolicySnapshot.Capture(original).Revision, a.ArtifactRevision);
                worktree = Assert.IsType<string>((await store.GetRunAsync(id))!.WorktreePath);
                Directory.CreateDirectory(worktree);
                config.Repos["r"] = config.Repos["r"] with { ArtifactGeneration = changed };
                var notifierB = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var schedulerB = CreateScheduler(store, notifierB);
                var b = await schedulerB.SubmitAsync("text", "B", "PBI", "r");
                using (var stopB = new CancellationTokenSource())
                {
                    var loopB = schedulerB.RunLoopAsync(stopB.Token);
                    try { await notifierB.WaitForRunStateAsync(b.Id, RunState.Failed); }
                    finally { stopB.Cancel(); await loopB.WaitAsync(TimeSpan.FromSeconds(10)); }
                }
                Assert.Equal(2, observations.Count);
                Assert.Equal(ArtifactPolicySnapshot.Capture(changed).Revision, observations[1].ArtifactRevision);
                Assert.NotEqual(a.ArtifactRevision, observations[1].ArtifactRevision);
                var notifierResume = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var schedulerResume = CreateScheduler(store, notifierResume);
                Assert.NotNull(await schedulerResume.RetryAsync(id, null));
                using (var stopResume = new CancellationTokenSource())
                {
                    var loopResume = schedulerResume.RunLoopAsync(stopResume.Token);
                    try
                    {
                        await notifierResume.WaitForRunStateAsync(id, RunState.Paused);
                        var retained = observations[2];
                        Assert.Equal(a.ArtifactRow, retained.ArtifactRow);
                        Assert.NotNull(await schedulerResume.ResumeAsync(id));
                        await notifierResume.WaitForRunStateAsync(id, RunState.Failed);
                        Assert.Equal(4, observations.Count);
                        var resumed = observations[3];
                        Assert.Same(retained.Context, resumed.Context);
                        Assert.Equal(a.ArtifactRevision, resumed.ArtifactRevision);
                        Assert.Equal(a.ArtifactRow, resumed.ArtifactRow);
                        Assert.Equal(a.ArtifactRevision, retained.Context.CapturedArtifactPolicy!.Policy.Revision);
                    }
                    finally { stopResume.Cancel(); await loopResume.WaitAsync(TimeSpan.FromSeconds(10)); }
                }
            }
            Directory.CreateDirectory(worktree);
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var scheduler = CreateScheduler(store, notifier);
                Assert.NotNull(await scheduler.RetryAsync(id, null));
                using var stop = new CancellationTokenSource();
                var loop = scheduler.RunLoopAsync(stop.Token);
                try { await notifier.WaitForRunStateAsync(id, RunState.Succeeded); }
                finally { stop.Cancel(); await loop.WaitAsync(TimeSpan.FromSeconds(10)); }
            }
            Assert.Equal(5, observations.Count);
            Assert.NotSame(observations[3].Context, observations[4].Context);
            Assert.Equal(observations[0].ArtifactRevision, observations[4].ArtifactRevision);
            Assert.Equal(observations[0].ArtifactRow, observations[4].ArtifactRow);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        RunScheduler CreateScheduler(SqliteRunStore store, RecordingNotifier notifier)
        {
            var selector = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(), new RulesLocation(rules, true));
            return new RunScheduler(store, runner, new ObservingPipeline(selector, database, observations), workspaces, config, notifier, root, passRetryDelay: TimeSpan.Zero);
        }
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("revision")]
    [InlineData("format_version")]
    public async Task Unreadable_artifact_capture_fails_retry_before_workspace(string damage)
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-damage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var database = Path.Combine(root, "runs.db");
        var rules = Path.Combine(root, "rules");
        Directory.CreateDirectory(rules);
        var workspaces = new FakeWorkspaceProvider();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(false, "first attempt", 0, 0));
        var config = new FactoryConfig { MaxActiveRuns = 1, MaxAttempts = 1, MaxReplans = 0,
            Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(root, "repo"), Review = false, Investigate = false } } };
        try
        {
            long id;
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var scheduler = CreateScheduler(store, notifier);
                id = (await scheduler.SubmitAsync("text", "First", "PBI", "r")).Id;
                using var stop = new CancellationTokenSource();
                var loop = scheduler.RunLoopAsync(stop.Token);
                try { await notifier.WaitForRunStateAsync(id, RunState.Failed); }
                finally { stop.Cancel(); await loop.WaitAsync(TimeSpan.FromSeconds(10)); }
            }
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = damage switch {
                "payload" => "UPDATE artifact_policies SET payload = '{' WHERE run_id = $id",
                "revision" => "UPDATE artifact_policies SET revision = 'wrong' WHERE run_id = $id",
                _ => "UPDATE artifact_policies SET format_version = 999 WHERE run_id = $id" };
            command.Parameters.AddWithValue("$id", id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            async Task<string> Row()
            {
                command.CommandText = "SELECT format_version, revision, payload, source, captured_at FROM artifact_policies WHERE run_id = $id";
                await using var reader = await command.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                return string.Join("|", Enumerable.Range(0, 5).Select(i => reader.GetValue(i).ToString()));
            }
            var damaged = await Row();
            config.Repos["r"] = config.Repos["r"] with { ArtifactGeneration = new ArtifactGenerationConfig { Enabled = true, Projects = new() { ["app"] = new() { Project = "app.csproj" } }, AllowedDestinations = ["output/**"], AllowedExtensions = [".txt"], ProtectedPaths = ["new/**"], MaxFiles = 4 } };
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var scheduler = CreateScheduler(store, notifier);
                var workspaceCalls = workspaces.Calls.Count;
                var agentCalls = runner.Requests.Count;
                var refusal = await Assert.ThrowsAsync<ProceedRefusedException>(() => scheduler.RetryAsync(id, null));
                Assert.False(string.IsNullOrWhiteSpace(refusal.Message));
                var executions = await store.ListExecutionsAsync(id);
                Assert.Equal("load-rules", executions.Last().Stage);
                Assert.Equal(ExecutionState.Failed, executions.Last().State);
                Assert.Equal(workspaceCalls, workspaces.Calls.Count);
                Assert.Equal(agentCalls, runner.Requests.Count);

                // A failed diagnostic write must not leave the newly created execution running.
                var flaky = new FlakyRunStore(store) { FailAppendForStage = "load-rules" };
                var selector = new PipelineSelector(flaky, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(), new RulesLocation(rules, true));
                var failingScheduler = new RunScheduler(flaky, runner, selector, workspaces, config, notifier, root, passRetryDelay: TimeSpan.Zero);
                await Assert.ThrowsAsync<InvalidOperationException>(() => failingScheduler.RetryAsync(id, null));
                var failedWrite = (await store.ListExecutionsAsync(id)).Last();
                Assert.Equal("load-rules", failedWrite.Stage);
                Assert.Equal(ExecutionState.Failed, failedWrite.State);
                Assert.Equal(workspaceCalls, workspaces.Calls.Count);
                Assert.Equal(agentCalls, runner.Requests.Count);
            }
            Assert.Equal(damaged, await Row());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        RunScheduler CreateScheduler(SqliteRunStore store, RecordingNotifier notifier)
        {
            var selector = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(), new RulesLocation(rules, true));
            return new RunScheduler(store, runner, selector, workspaces, config, notifier, root, passRetryDelay: TimeSpan.Zero);
        }
    }

    [Fact]
    public async Task Reopened_retry_observes_original_rules_before_workspace_preparation()
    {
        var root = Path.Combine(Path.GetTempPath(), "cfactory-preflight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var rules = Path.Combine(root, "rules");
        Directory.CreateDirectory(rules);
        var ruleFile = Path.Combine(rules, "general.md");
        var database = Path.Combine(root, "runs.db");
        var repo = Path.Combine(root, "repo");
        const string header = "---\nkind: coding\n---\n";
        var observations = new List<Observation>();
        var workspaces = new FakeWorkspaceProvider();
        var runner = new FakeAgentRunner();
        runner.Script(new AgentResult(false, "failure after preflight", 0, 0), new AgentResult(true, null, 0, 0));
        var config = new FactoryConfig
        {
            MaxActiveRuns = 1, MaxAttempts = 1, MaxReplans = 0,
            Repos = new() { ["r"] = new RepoConfig { Path = repo, Review = false, Investigate = false } },
        };
        try
        {
            await File.WriteAllTextAsync(ruleFile, header + "Original guidance.\n");
            long id;
            string worktree;
            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var scheduler = CreateScheduler(store, notifier);
                var run = await scheduler.SubmitAsync("text", "First", "PBI", "r");
                id = run.Id;
                using var stop = new CancellationTokenSource();
                var loop = scheduler.RunLoopAsync(stop.Token);
                try
                {
                    await notifier.WaitForRunStateAsync(id, RunState.Failed);
                    Assert.Contains("failure after preflight", (await store.GetRunAsync(id))!.FailureReason);
                    worktree = Assert.IsType<string>((await store.GetRunAsync(id))!.WorktreePath);
                }
                finally
                {
                    stop.Cancel();
                    await loop.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            var first = Assert.Single(observations);
            Assert.Equal(first.RowRevision, first.ContextRevision);
            Assert.Contains("Original guidance.", first.Payload);
            await File.WriteAllTextAsync(ruleFile, header + "Changed guidance.\n");
            Directory.CreateDirectory(worktree); // The fake provider does not materialize the worktree.

            await using (var store = new SqliteRunStore(database, TimeProvider.System))
            {
                await store.InitializeAsync();
                var notifier = new RecordingNotifier { WaitTimeout = TimeSpan.FromSeconds(15) };
                var scheduler = CreateScheduler(store, notifier);
                Assert.NotNull(await scheduler.RetryAsync(id, null));
                using var stop = new CancellationTokenSource();
                var loop = scheduler.RunLoopAsync(stop.Token);
                try { await notifier.WaitForRunStateAsync(id, RunState.Succeeded); }
                finally
                {
                    stop.Cancel();
                    await loop.WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            Assert.Equal(2, observations.Count);
            var retry = observations[1];
            Assert.NotSame(first.Context, retry.Context);
            Assert.Equal(id, retry.Context.Run.Id);
            Assert.Equal(first.RowRevision, retry.ContextRevision);
            Assert.Equal(first.RowRevision, retry.RowRevision);
            Assert.Equal(first.Payload, retry.Payload);
            Assert.Equal(ArtifactPolicySnapshot.Capture(null).Revision, first.ArtifactRevision);
            Assert.Equal(first.ArtifactRevision, retry.ArtifactRevision);
            Assert.Equal(first.ArtifactRow, retry.ArtifactRow);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }

        RunScheduler CreateScheduler(SqliteRunStore store, RecordingNotifier notifier)
        {
            var selector = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), new FakeCommandRunner(),
                new RulesLocation(rules, true));
            return new RunScheduler(store, runner, new ObservingPipeline(selector, database, observations), workspaces, config,
                notifier, root, passRetryDelay: TimeSpan.Zero);
        }
    }
}
