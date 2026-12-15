using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed class ArtifactPolicyPreflightTests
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

    private sealed record Observation(RunContext Context, string ContextRevision, string RowRevision, string Payload);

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
            observations.Add(new Observation(context, RuleSnapshot.Capture(context.Rules).Revision, reader.GetString(0), reader.GetString(1)));
            await reader.DisposeAsync();
            return await inner.ExecuteAsync(context, write, ct);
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
