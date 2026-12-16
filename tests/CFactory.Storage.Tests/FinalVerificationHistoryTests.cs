using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class FinalVerificationHistoryTests
{
    [Fact]
    public async Task Upgrade_from_v25_preserves_enrollment_and_existing_task_evidence_on_reopen()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "state.db");
        try
        {
            await using var store = new SqliteRunStore(path, TimeProvider.System);
            await store.InitializeAsync();
            var run = await store.AddEnrolledRunAsync("text", "run", PbiSnapshot.Create("body"), "repo", "/repo", [new() { Name = "build" }]);
            await store.AddTasksAsync(run.Id, 1, [new TaskDraft("task", "description", ["AC1"], ["src"])]);
            await store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("task-build", true, 0, TimeSpan.FromSeconds(2))]);
            var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: 1);
            await store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 1, 2, null);
            var legacy = await store.AddRunAsync("text", "legacy", PbiSnapshot.Create("body"));
            await store.SetRunStateAsync(legacy.Id, RunState.Running);
            Assert.True(await store.TryAllocateAutomaticFinalReviewRepairAsync(legacy.Id, 1, 3, ["1:0"], [new TaskDraft("fix", "repair", ["AC1"], ["src"])], "automatic"));
            var allocation = await store.GetAutomaticFinalReviewRepairAsync(legacy.Id);
            var reviewExecution = await store.AddExecutionAsync(legacy.Id, "review", "reviewer", "");
            await store.AddReviewAsync(legacy.Id, new Review(1, reviewExecution.Id, true, "review", [], []));
            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers; DROP TABLE final_verification_outcomes; DROP TABLE final_verification_invocations; PRAGMA user_version=25;";
                await cmd.ExecuteNonQueryAsync();
            }
            await using var upgraded = new SqliteRunStore(path, TimeProvider.System);
            await upgraded.InitializeAsync();
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.Equal("build", Assert.Single((await reopened.GetFinalVerificationEnrollmentAsync(run.Id))!).Name);
            Assert.Equal("task", Assert.Single(await reopened.ListTasksAsync(run.Id)).Title);
            Assert.Equal("task-build", Assert.Single(await reopened.ListVerifyResultsAsync(run.Id)).Name);
            Assert.Equal(execution.Id, Assert.Single(await reopened.ListExecutionsAsync(run.Id)).Id);
            Assert.Empty(await reopened.ListFinalVerificationsAsync(run.Id));
            Assert.Equal(allocation, await reopened.GetAutomaticFinalReviewRepairAsync(legacy.Id));
            Assert.Equal(allocation!.TaskNumber, Assert.Single(await reopened.ListTasksAsync(legacy.Id)).Number);
            Assert.Equal(allocation.Round, Assert.Single(await reopened.ListReviewDecisionsAsync(legacy.Id)).Round);
            await using (var conn = new SqliteConnection($"Data Source={path}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM automatic_final_review_repairs a JOIN review_decisions d ON d.id=a.decision_id AND d.run_id=a.run_id AND d.round=a.round JOIN tasks t ON t.run_id=a.run_id AND t.number=a.task_number WHERE a.run_id=$run AND d.id=$decision";
                cmd.Parameters.AddWithValue("$run", legacy.Id);
                cmd.Parameters.AddWithValue("$decision", allocation.DecisionId);
                Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
            }
            Assert.Equal("review", Assert.Single(await reopened.ListReviewsAsync(legacy.Id)).Summary);
            Assert.Null(await reopened.GetFinalVerificationEnrollmentAsync(legacy.Id));
            Assert.Null(await reopened.FindFinalVerificationPassAsync(legacy.Id, "A"));
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Pass_requires_one_completed_execution_with_every_ordered_passing_outcome()
    {
        var dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "state.db");
        try
        {
            await using var store = new SqliteRunStore(path, TimeProvider.System);
            await store.InitializeAsync();
            var run = await store.AddEnrolledRunAsync("text", "run", PbiSnapshot.Create("body"), "repo", "/repo", [new() { Name = "one" }, new() { Name = "two" }]);
            await store.AddTasksAsync(run.Id, 1, [new TaskDraft("task", "description", ["AC1"], ["src"])]);
            await store.SetTaskDoneAsync(run.Id, 1, "commit", ["file.cs"]);
            await store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("task-check", true, 0, TimeSpan.FromSeconds(4))]);
            await store.SetRunCommitAsync(run.Id, "commit", ["file.cs"]);
            var runBefore = await store.GetRunAsync(run.Id);
            var taskBefore = Assert.Single(await store.ListTasksAsync(run.Id));
            var verifyBefore = Assert.Single(await store.ListVerifyResultsAsync(run.Id));
            var other = await store.AddEnrolledRunAsync("text", "other", PbiSnapshot.Create("body"), "repo", "/repo", [new() { Name = "one" }]);
            var invalid = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "", task: 1);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartFinalVerificationAsync(run.Id, "A", invalid.Id));
            var foreign = await store.AddExecutionAsync(other.Id, "final-verification", "factory", "");
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartFinalVerificationAsync(run.Id, "A", foreign.Id));
            async Task<(long Id, long Execution)> Start(string sha)
            {
                var e = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
                return (await store.StartFinalVerificationAsync(run.Id, sha, e.Id), e.Id);
            }
            async Task Outcome(long id, int position, FinalVerificationOutcome status = FinalVerificationOutcome.Passed) =>
                await store.AddFinalVerificationOutcomeAsync(id, new(position, position == 0 ? "one" : "two", status, status == FinalVerificationOutcome.Passed ? 0 : null, TimeSpan.FromSeconds(1)));
            var ended = await store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
            await store.FinishExecutionAsync(ended.Id, ExecutionState.Succeeded, 0, 0, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.StartFinalVerificationAsync(run.Id, "A", ended.Id));
            var incomplete = await Start("incomplete");
            await Outcome(incomplete.Id, 0); await Outcome(incomplete.Id, 1);
            await store.FinishExecutionAsync(incomplete.Execution, ExecutionState.Succeeded, 0, 0, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteFinalVerificationAsync(incomplete.Id));
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "incomplete"));
            var stopped = await Start("stopped");
            await Outcome(stopped.Id, 0); await Outcome(stopped.Id, 1);
            await store.CompleteFinalVerificationAsync(stopped.Id);
            await store.FinishExecutionAsync(stopped.Execution, ExecutionState.Stopped, 0, 0, null);
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "stopped"));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => store.FinishExecutionAsync(stopped.Execution, ExecutionState.Succeeded, 0, 0, null));
            var swapped = await Start("swapped");
            await store.AddFinalVerificationOutcomeAsync(swapped.Id, new(0, "two", FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
            await store.AddFinalVerificationOutcomeAsync(swapped.Id, new(1, "one", FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
            await store.CompleteFinalVerificationAsync(swapped.Id);
            await store.FinishExecutionAsync(swapped.Execution, ExecutionState.Succeeded, 0, 0, null);
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "swapped"));
            var first = await Start("A");
            await Outcome(first.Id, 0);
            await store.FinishExecutionAsync(first.Execution, ExecutionState.Stopped, 0, 0, null);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Outcome(first.Id, 1));
            var second = await Start("A");
            await Outcome(second.Id, 1);
            await store.CompleteFinalVerificationAsync(second.Id);
            await store.FinishExecutionAsync(second.Execution, ExecutionState.Succeeded, 0, 0, null);
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "A"));
            foreach (var status in new[] { FinalVerificationOutcome.Failed, FinalVerificationOutcome.TimedOut, FinalVerificationOutcome.Cancelled })
            {
                var bad = await Start("A");
                await Outcome(bad.Id, 0); await Outcome(bad.Id, 1, status);
                await store.CompleteFinalVerificationAsync(bad.Id);
                await store.FinishExecutionAsync(bad.Execution, ExecutionState.Succeeded, 0, 0, null);
                Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "A"));
            }
            var good = await Start("A");
            await Outcome(good.Id, 0); await Outcome(good.Id, 1);
            await store.CompleteFinalVerificationAsync(good.Id);
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "A"));
            await store.FinishExecutionAsync(good.Execution, ExecutionState.Succeeded, 0, 0, null);
            Assert.Equal(good.Id, (await store.FindFinalVerificationPassAsync(run.Id, "A"))!.Id);
            Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, "B"));
            Assert.Null(await store.FindFinalVerificationPassAsync(other.Id, "A"));
            var earlier = (await store.ListFinalVerificationsAsync(run.Id)).Single(i => i.Id == good.Id);
            var b = await Start("B");
            await Outcome(b.Id, 0); await Outcome(b.Id, 1);
            await store.CompleteFinalVerificationAsync(b.Id);
            await store.FinishExecutionAsync(b.Execution, ExecutionState.Succeeded, 0, 0, null);
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            Assert.Equal(good.Id, (await reopened.FindFinalVerificationPassAsync(run.Id, "A"))!.Id);
            Assert.Equal(b.Id, (await reopened.FindFinalVerificationPassAsync(run.Id, "B"))!.Id);
            var saved = (await reopened.ListFinalVerificationsAsync(run.Id)).Single(i => i.Id == good.Id);
            Assert.Equal(earlier with { Outcomes = saved.Outcomes }, saved);
            Assert.Equal(earlier.Outcomes, saved.Outcomes);
            var taskAfter = Assert.Single(await reopened.ListTasksAsync(run.Id));
            var runAfter = await reopened.GetRunAsync(run.Id);
            Assert.Equal(runBefore!.CommitSha, runAfter!.CommitSha);
            Assert.Equal(runBefore.ChangedFiles, runAfter.ChangedFiles);
            Assert.Equal(taskBefore.CommitSha, taskAfter.CommitSha);
            Assert.Equal(taskBefore.ChangedFiles, taskAfter.ChangedFiles);
            Assert.Equal(verifyBefore, Assert.Single(await reopened.ListVerifyResultsAsync(run.Id)));
            Assert.Equal(10, (await reopened.ListFinalVerificationsAsync(run.Id)).Count);
            Assert.Equal(2, (await reopened.GetFinalVerificationEnrollmentAsync(run.Id))!.Count);
        }
        finally { SqliteConnection.ClearAllPools(); if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
