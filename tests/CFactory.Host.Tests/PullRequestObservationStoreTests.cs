using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class PullRequestObservationStoreTests
{
    internal static async Task<long> SeedRelatedAsync(IRunStore store, long id)
    {
        await store.SetRunWorkspaceAsync(id, "saved-branch", "saved-worktree");
        await store.SetRunCommitAsync(id, "abc123", ["src/file.cs"]);
        await store.AddTasksAsync(id, 1, [new TaskDraft("Task", "Description", ["AC1"], ["src"])]);
        await store.SetTaskDoneAsync(id, 1, "abc123", ["src/file.cs"], 12, 3);
        var execution = await store.AddExecutionAsync(id, "implement", "implement", "sonnet", task: 1);
        await store.AppendOutputAsync(execution.Id, "text", "Saved output");
        await store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 100, 20, null,
            new ExecutionUsage(10, 5, 0.25m, 2, 300));
        await store.AddReviewAsync(id, new Review(1, execution.Id, true, "Saved review", ["src/file.cs"], [], Task: 1));
        await store.AddFeedbackAsync(id, "implement", AttemptFeedback.Create(1, "agent", "reason", "summary", "details", []), task: 1);
        await store.AddInterventionAsync(id, "operator", "Saved intervention");
        return execution.Id;
    }

    internal static async Task<string> RelatedSnapshotAsync(IRunStore store, long id, long executionId) =>
        JsonSerializer.Serialize(new
        {
            Executions = await store.ListExecutionsAsync(id),
            Output = await store.ListOutputAsync(executionId),
            Tasks = await store.ListTasksAsync(id),
            Reviews = await store.ListReviewsAsync(id),
            Feedback = await store.ListStoredFeedbackAsync(id),
            Interventions = await store.ListInterventionsAsync(id)
        });

    [Fact]
    public async Task Sqlite_observation_changes_no_related_data_or_other_run()
    {
        var dir = Directory.CreateTempSubdirectory("cfactory-observation-");
        try
        {
            await using var store = new SqliteRunStore(Path.Combine(dir.FullName, "runs.db"), TimeProvider.System);
            await store.InitializeAsync();
            await AssertNarrowWriteAsync(store);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            dir.Delete(true);
        }
    }

    private static async Task AssertNarrowWriteAsync(IRunStore store)
    {
        var run = await PullRequestSyncTests.Seed(store, true);
        var other = await PullRequestSyncTests.Seed(store, false);
        var execution = await SeedRelatedAsync(store, run.Id);
        var otherExecution = await SeedRelatedAsync(store, other.Id);
        var before = (await store.GetRunAsync(run.Id))!;
        var otherBefore = await store.GetRunAsync(other.Id);
        var related = await RelatedSnapshotAsync(store, run.Id, execution);
        var otherRelated = await RelatedSnapshotAsync(store, other.Id, otherExecution);
        var synced = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var observed = await store.SetRunPullRequestObservationAsync(run.Id, "merged", synced.AddDays(-2), synced);
        Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(observed with { PullRequestStatus = null, PullRequestMergedAt = null, PullRequestSyncedAt = null }));
        Assert.Equal(JsonSerializer.Serialize(observed), JsonSerializer.Serialize(await store.GetRunAsync(run.Id)));
        Assert.Equal("merged", observed.PullRequestStatus);
        Assert.Equal(synced.AddDays(-2), observed.PullRequestMergedAt);
        Assert.Equal(synced, observed.PullRequestSyncedAt);
        Assert.Equal(JsonSerializer.Serialize(otherBefore), JsonSerializer.Serialize(await store.GetRunAsync(other.Id)));
        Assert.Equal(related, await RelatedSnapshotAsync(store, run.Id, execution));
        Assert.Equal(otherRelated, await RelatedSnapshotAsync(store, other.Id, otherExecution));
    }

    [Fact]
    public async Task In_memory_and_delegating_stores_preserve_related_data()
    {
        await AssertNarrowWriteAsync(new InMemoryRunStore());
        await AssertNarrowWriteAsync(new FlakyRunStore(new InMemoryRunStore()));
        await AssertNarrowWriteAsync(new GatedRunStore(new InMemoryRunStore()));
    }

    [Fact]
    public async Task Flaky_observation_forwarding_does_not_consume_failure_injection()
    {
        var inner = new InMemoryRunStore();
        var store = new FlakyRunStore(inner);
        var run = await PullRequestSyncTests.Seed(store, true);
        var execution = await SeedRelatedAsync(store, run.Id);
        store.FailListRunsTimes(1);
        store.FailAppendOutputTimes(1);
        store.FailSetStateTo = RunState.Failed;
        store.FailListFeedback = true;
        var observed = await store.SetRunPullRequestObservationAsync(run.Id, "open", null, DateTimeOffset.UtcNow);
        Assert.Equal(observed, await inner.GetRunAsync(run.Id));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ListRunsAsync());
        Assert.Equal(observed, Assert.Single(await store.ListRunsAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AppendOutputAsync(execution, "text", "blocked"));
        await store.AppendOutputAsync(execution, "text", "allowed");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetRunStateAsync(run.Id, RunState.Failed));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.ListFeedbackAsync(run.Id));
        Assert.Equal(observed, await inner.GetRunAsync(run.Id));
    }

    [Fact]
    public async Task Gated_observation_write_forwards_without_bypassing_or_consuming_read_gates()
    {
        var inner = new InMemoryRunStore();
        var store = new GatedRunStore(inner);
        var run = await PullRequestSyncTests.Seed(store, true);
        var gate = store.Block();
        var read = store.GetRunAsync(run.Id);
        var executions = store.ListExecutionsAsync(run.Id);
        try
        {
            await gate.Entered.WaitAsync(TimeSpan.FromSeconds(5));
            var observed = await store.SetRunPullRequestObservationAsync(run.Id, "draft", null, DateTimeOffset.UtcNow)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(observed, await inner.GetRunAsync(run.Id));
            Assert.False(read.IsCompleted);
            Assert.False(executions.IsCompleted);
        }
        finally { gate.Release(); }
        Assert.Equal("draft", (await read)!.PullRequestStatus);
        Assert.Empty(await executions);
    }
}
