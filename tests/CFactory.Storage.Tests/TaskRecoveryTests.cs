using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class TaskRecoveryTests
{
    [Fact]
    public async Task Claims_are_exclusive_source_bound_and_only_the_owner_can_release_after_reopen()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            await using var first = new SqliteRunStore(path, TimeProvider.System);
            await using var second = new SqliteRunStore(path, TimeProvider.System);
            await first.InitializeAsync();
            await second.InitializeAsync();
            var run = await first.AddRunAsync("text", "task", PbiSnapshot.Create("body"));
            var task = Assert.Single(await first.AddTasksAsync(run.Id, 1, [new TaskDraft("one", "work", [], [])]));
            var execution = await first.AddExecutionAsync(run.Id, "implement", "implement", "model", task: task.Number);
            Assert.Null(await first.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id));
            await first.SetTaskStateAsync(run.Id, task.Number, TaskState.Failed);
            await first.SetRunStateAsync(run.Id, RunState.Running);
            await first.SetRunStateAsync(run.Id, RunState.Failed);
            Assert.Null(await first.TryClaimTaskRecoveryAsync(run.Id, 2, task.Number, execution.Id));
            Assert.Null(await first.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number + 1, execution.Id));
            Assert.Null(await first.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id + 1));
            Assert.Null(await first.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id)); // Still running.
            await first.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, "provider error");
            using var ready = new CountdownEvent(2);
            using var start = new ManualResetEventSlim();
            Task<TaskRecoveryClaim?> Compete(SqliteRunStore store) => Task.Run(async () =>
            {
                ready.Signal();
                start.Wait();
                return await store.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id);
            });
            var a = Compete(first);
            var b = Compete(second);
            Assert.True(ready.Wait(TimeSpan.FromSeconds(10)));
            start.Set();
            var claims = await Task.WhenAll(a, b);
            var claim = Assert.Single(claims.OfType<TaskRecoveryClaim>());
            Assert.Single(claims, c => c is null);
            Assert.Null(await second.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id));
            Assert.False(await second.ReleaseTaskRecoveryClaimAsync(claim with { Owner = "loser" }));
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.Null(await reopened.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id));
            Assert.False(await reopened.ReleaseTaskRecoveryClaimAsync(claim with { Owner = "not-the-owner" }));
            Assert.True(await reopened.ReleaseTaskRecoveryClaimAsync(claim));
            Assert.False(await reopened.ReleaseTaskRecoveryClaimAsync(claim));
            Assert.NotNull(await second.TryClaimTaskRecoveryAsync(run.Id, 1, task.Number, execution.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Claim_selects_latest_failed_implementation_not_a_later_review_or_old_plan()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            await using var store = new SqliteRunStore(path, TimeProvider.System);
            await store.InitializeAsync();
            var run = await store.AddRunAsync("text", "task", PbiSnapshot.Create("body"));
            var oldTask = Assert.Single(await store.AddTasksAsync(run.Id, 1, [new TaskDraft("old", "work", [], [])]));
            var oldExecution = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: oldTask.Number);
            await store.FinishExecutionAsync(oldExecution.Id, ExecutionState.Failed, 0, 0, "old");
            await store.SetTaskStateAsync(run.Id, oldTask.Number, TaskState.Failed);
            var task = Assert.Single(await store.AddTasksAsync(run.Id, 2, [new TaskDraft("new", "work", [], [])]));
            var earlier = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: task.Number);
            await store.FinishExecutionAsync(earlier.Id, ExecutionState.Failed, 0, 0, "earlier");
            var current = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 2, task.Number);
            await store.FinishExecutionAsync(current.Id, ExecutionState.Failed, 0, 0, "rejected");
            var review = await store.AddExecutionAsync(run.Id, "review", "review", "model", 2, task.Number);
            await store.FinishExecutionAsync(review.Id, ExecutionState.Succeeded, 0, 0, null);
            await store.SetTaskStateAsync(run.Id, task.Number, TaskState.Failed);
            await store.SetRunStateAsync(run.Id, RunState.Running);
            await store.SetRunStateAsync(run.Id, RunState.Failed);
            Assert.Null(await store.TryClaimTaskRecoveryAsync(run.Id, 1, oldTask.Number, oldExecution.Id));
            Assert.Null(await store.TryClaimTaskRecoveryAsync(run.Id, 2, task.Number, earlier.Id));
            Assert.Null(await store.TryClaimTaskRecoveryAsync(run.Id, 2, task.Number, review.Id));
            Assert.NotNull(await store.TryClaimTaskRecoveryAsync(run.Id, 2, task.Number, current.Id));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task Checkpoint_and_failure_context_survive_reopen_and_are_source_bound()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".db");
        try
        {
            TaskCheckpoint checkpoint;
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var run = await store.AddRunAsync("text", "task", PbiSnapshot.Create("body"));
                var task = Assert.Single(await store.AddTasksAsync(run.Id, 2, [new TaskDraft("one", "work", [], [])]));
                var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: task.Number);
                checkpoint = new TaskCheckpoint(run.Id, task.Plan, task.Number, execution.Id,
                    new WorkspaceCheckpoint("repo", "worktree", "gitdir", "branch", "head", "tree", "content"),
                    "provider", "interrupted\nwith diagnostic");
                await store.SaveTaskCheckpointAsync(checkpoint);
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveTaskCheckpointAsync(checkpoint with { Plan = 99 }));
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveTaskCheckpointAsync(checkpoint with { ExecutionId = execution.Id + 1 }));
            }
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                Assert.Equal(checkpoint, await store.GetTaskCheckpointAsync(checkpoint.RunId, checkpoint.Plan, checkpoint.TaskNumber, checkpoint.ExecutionId));
                Assert.Null(await store.GetTaskCheckpointAsync(checkpoint.RunId, checkpoint.Plan + 1, checkpoint.TaskNumber, checkpoint.ExecutionId));
                Assert.Null(await store.GetTaskCheckpointAsync(checkpoint.RunId, checkpoint.Plan, checkpoint.TaskNumber + 1, checkpoint.ExecutionId));
                Assert.Null(await store.GetTaskCheckpointAsync(checkpoint.RunId + 1, checkpoint.Plan, checkpoint.TaskNumber, checkpoint.ExecutionId));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
