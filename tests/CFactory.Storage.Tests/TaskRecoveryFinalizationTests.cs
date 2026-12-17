using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class TaskRecoveryFinalizationTests : IAsyncDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "recovery-finalize-" + Guid.NewGuid() + ".db");
    private SqliteRunStore Open() => new(_path, TimeProvider.System);

    private async Task<(TaskRecoveryClaim Claim, PlanTask Done, TaskCheckpoint Checkpoint)> SeedAsync(SqliteRunStore store)
    {
        await store.InitializeAsync();
        var run = await store.AddRunAsync("text", "work", PbiSnapshot.Create("body"), "r", "repo");
        var tasks = await store.AddTasksAsync(run.Id, 1, [new("done", "accepted", [], []),
            new("failed", "source", ["AC1"], ["src"], FixRound: 2, Evidence: new("AC1", "input", "output"))
                { PanelAssignment = new(["8:1"], ["9:criterion:AC1"]) },
            new("pending", "next", [], []), new("blocked", "later", [], [], BlockedOn: "package", BlockedReason: "publish")]);
        var done = await store.SetTaskDoneAsync(run.Id, tasks[0].Number, "accepted-sha", ["done.cs"]);
        await store.SetTaskStateAsync(run.Id, tasks[1].Number, TaskState.Failed);
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "m", task: tasks[1].Number);
        await store.FinishExecutionAsync(execution.Id, ExecutionState.Failed, 1, 2, "provider interrupted");
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "review", "review-rejected", "bad", "R7-B1 missing case", []), tasks[1].Number);
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.SetRunStateAsync(run.Id, RunState.Failed, "provider interrupted");
        var checkpoint = new TaskCheckpoint(run.Id, 1, tasks[1].Number, execution.Id,
            new("repo", "worktree", "git", "branch", "head", "tree", "bytes"), "provider-interruption", "provider interrupted");
        await store.SaveTaskCheckpointAsync(checkpoint);
        return ((await store.TryClaimTaskRecoveryAsync(run.Id, 1, tasks[1].Number, execution.Id))!, done, checkpoint);
    }

    [Theory]
    [InlineData(TaskRecoveryMode.Resume)]
    [InlineData(TaskRecoveryMode.Clean)]
    public async Task Completion_is_atomic_source_bound_and_survives_reopen(TaskRecoveryMode mode)
    {
        TaskRecoveryClaim claim;
        PlanTask done;
        TaskCheckpoint checkpoint;
        await using (var store = Open())
        {
            (claim, done, checkpoint) = await SeedAsync(store);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteTaskRecoveryAsync(claim with { Owner = "wrong" }, mode, "note"));
            Assert.Equal(4, (await store.ListTasksAsync(claim.RunId)).Count);
            var queued = await store.CompleteTaskRecoveryAsync(claim, mode, "note");
            Assert.Equal(RunState.Queued, queued.State);
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var tasks = await reopened.ListTasksAsync(claim.RunId);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(done), System.Text.Json.JsonSerializer.Serialize(tasks[0]));
        Assert.Equal([TaskState.Done, TaskState.Replaced, TaskState.Replaced, TaskState.Replaced, TaskState.Pending, TaskState.Pending, TaskState.Blocked], tasks.Select(t => t.State));
        var resumed = tasks[4];
        Assert.Equal(tasks[1].Criteria, resumed.Criteria);
        Assert.Equal(tasks[1].Areas, resumed.Areas);
        Assert.Equal(tasks[1].Evidence, resumed.Evidence);
        Assert.Equal(tasks[1].FixRound, resumed.FixRound);
        foreach (var number in new[] { tasks[1].Number, resumed.Number })
        {
            var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(claim.RunId, number));
            Assert.Equal(["8:1"], assignment.Findings);
            Assert.Equal(["9:criterion:AC1"], assignment.CriterionContext);
        }
        Assert.Null(await reopened.GetPanelRepairAssignmentAsync(claim.RunId, tasks[5].Number));
        Assert.Contains("Developer's note: note", resumed.Description);
        Assert.Equal("package", tasks[6].BlockedOn);
        Assert.Equal("publish", tasks[6].BlockedReason);
        var handoff = await reopened.GetTaskRecoveryHandoffAsync(claim.RunId, resumed.Number);
        if (mode == TaskRecoveryMode.Resume) Assert.Equal(new TaskRecoveryHandoff(checkpoint, "note"), handoff);
        else Assert.Null(handoff);
        Assert.Null(await reopened.GetTaskRecoveryHandoffAsync(claim.RunId, tasks[5].Number));
        var retry = Assert.Single(await reopened.ListExecutionsAsync(claim.RunId), e => e.Stage == "retry");
        Assert.Equal(ExecutionState.Succeeded, retry.State);
        Assert.Single(await reopened.ListOutputAsync(retry.Id));
        Assert.Single(await reopened.ListFeedbackAsync(claim.RunId, "implement", claim.TaskNumber));
        Assert.Empty(await reopened.ListFeedbackAsync(claim.RunId, "implement", resumed.Number));
        Assert.Contains(await reopened.ListExecutionsAsync(claim.RunId), e => e.Id == claim.ExecutionId && e.Task == claim.TaskNumber);
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.CompleteTaskRecoveryAsync(claim, mode, "replay"));
        Assert.Null(await reopened.TryClaimTaskRecoveryAsync(claim.RunId, claim.Plan, claim.TaskNumber, claim.ExecutionId));
        Assert.Equal(7, (await reopened.ListTasksAsync(claim.RunId)).Count);
    }

    [Fact]
    public async Task Failure_after_replacement_writes_rolls_back_everything_and_keeps_owner()
    {
        await using var store = Open();
        var (claim, _, _) = await SeedAsync(store);
        await using (var conn = new SqliteConnection($"Data Source={_path}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER fail_queue BEFORE UPDATE ON runs WHEN NEW.state='Queued' BEGIN SELECT RAISE(FAIL,'injected'); END;";
            await cmd.ExecuteNonQueryAsync();
        }
        await Assert.ThrowsAsync<SqliteException>(() => store.CompleteTaskRecoveryAsync(claim, TaskRecoveryMode.Resume, null));
        Assert.Equal(4, (await store.ListTasksAsync(claim.RunId)).Count);
        Assert.Equal(TaskState.Failed, (await store.ListTasksAsync(claim.RunId))[1].State);
        Assert.Equal(RunState.Failed, (await store.GetRunAsync(claim.RunId))!.State);
        Assert.DoesNotContain(await store.ListExecutionsAsync(claim.RunId), e => e.Stage == "retry");
        Assert.Null(await store.GetTaskRecoveryHandoffAsync(claim.RunId, 5));
        Assert.Null(await store.TryClaimTaskRecoveryAsync(claim.RunId, claim.Plan, claim.TaskNumber, claim.ExecutionId));
        Assert.True(await store.ReleaseTaskRecoveryClaimAsync(claim));
    }

    [Fact]
    public async Task Version_18_upgrade_keeps_queue_holds_and_does_not_invent_checkpoints()
    {
        await using var store = Open();
        var (claim, _, _) = await SeedAsync(store);
        await using (var conn = new SqliteConnection($"Data Source={_path}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = SchemaUpgradeTests.DropRouting + "DROP TABLE task_recovery_handoffs; DROP TABLE task_recovery_claims; DROP TABLE task_checkpoints; PRAGMA user_version=18;";
            await cmd.ExecuteNonQueryAsync();
        }
        await store.InitializeAsync();
        Assert.Null(await store.GetTaskCheckpointAsync(claim.RunId, claim.Plan, claim.TaskNumber, claim.ExecutionId));
        Assert.Equal(RunState.Failed, (await store.GetRunAsync(claim.RunId))!.State);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
        return ValueTask.CompletedTask;
    }
}
