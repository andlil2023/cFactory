using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class TaskRecoveryTests
{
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
