using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Storage.Tests;

public sealed class AutomaticFinalSuiteRepairTests : IAsyncDisposable
{
    private readonly DirectoryInfo dir = Directory.CreateTempSubdirectory("cf-suite-allocation-");
    private string Database => Path.Combine(dir.FullName, "run.db");
    private SqliteRunStore Open() => new(Database, TimeProvider.System);
    private const string Stage = "automatic-final-suite-repair";
    private static readonly TaskDraft Repair = new("Repair final-suite failure", "repair the failed check", [], [],
        Evidence: new TaskEvidence("", "failure", "pass") { RequiredTests = ["Inventory.Check"] });

    private static async Task<long> Run(SqliteRunStore s)
    {
        var r = await s.AddEnrolledRunAsync("text", "fixture", PbiSnapshot.Create("body"), "catalog", "/r",
            [new() { Name = "build" }, new() { Name = "suite" }]);
        await s.AddTasksAsync(r.Id, 1, [new("initial task", "", [], [])]);
        await s.SetRunStateAsync(r.Id, RunState.Running);
        await s.SetTaskDoneAsync(r.Id, 1, "A", []);
        await s.SetRunCommitAsync(r.Id, "A", []);
        return r.Id;
    }

    private static async Task<(long Invocation, long Execution)> Fail(SqliteRunStore s, long run, string sha = "A",
        FinalVerificationOutcome status = FinalVerificationOutcome.Failed, string name = "suite", bool skipFirst = false,
        ExecutionState end = ExecutionState.Failed)
    {
        var e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
        var id = await s.StartFinalVerificationAsync(run, sha, e.Id);
        if (!skipFirst) await s.AddFinalVerificationOutcomeAsync(id, new(0, "build", FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
        await s.AddFinalVerificationOutcomeAsync(id, new(1, name, status, status == FinalVerificationOutcome.Failed ? 1 : null, TimeSpan.Zero));
        await s.FinishExecutionAsync(e.Id, end, 0, 0, "command ended");
        return (id, e.Id);
    }

    [Fact]
    public async Task Competing_writers_allocate_once_and_second_failure_after_restart_cannot_allocate()
    {
        long run, execution, invocation;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            (invocation, execution) = await Fail(s, run);
            await using var other = Open();
            await other.InitializeAsync();
            var results = await Task.WhenAll(new[] { s, other }.Select(store => Task.Run(() =>
                store.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", invocation, 1, Repair))));
            Assert.Single(results, x => x.Status == AutomaticFinalSuiteRepairStatus.Allocated);
            Assert.Single(results, x => x.Status == AutomaticFinalSuiteRepairStatus.AlreadyAllocated);
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var repair = Assert.Single(await reopened.ListTasksAsync(run), t => t.Title == Repair.Title);
        Assert.Equal(TaskState.Pending, repair.State);
        Assert.Equal(["Inventory.Check"], repair.Evidence!.RequiredTests);
        var marker = Assert.Single(await reopened.ListExecutionsAsync(run), e => e.Stage == Stage);
        var audit = Assert.Single(await reopened.ListOutputAsync(marker.Id));
        Assert.Equal(Stage, audit.Kind);
        Assert.Contains($"execution {execution}, invocation {invocation}, command position 1, repair task {repair.Number}", audit.Text);
        Assert.Equal(ExecutionState.Failed, (await reopened.ListExecutionsAsync(run)).Single(e => e.Id == execution).State);
        await reopened.SetTaskDoneAsync(run, repair.Number, "B", []);
        await reopened.SetRunCommitAsync(run, "B", []);
        var second = await Fail(reopened, run, "B");
        var refused = await reopened.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "B", second.Invocation, 1, Repair);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.AlreadyAllocated, refused.Status);
        Assert.Equal(2, (await reopened.ListTasksAsync(run)).Count);
        Assert.Single(await reopened.ListExecutionsAsync(run), e => e.Stage == Stage);
    }

    [Theory]
    [InlineData("wrong-sha")]
    [InlineData("wrong-command")]
    [InlineData("wrong-plan")]
    [InlineData("wrong-run")]
    [InlineData("late-completion")]
    [InlineData("stopped-execution")]
    [InlineData("missing-build")]
    [InlineData("timeout")]
    [InlineData("cancelled")]
    [InlineData("stopped-run")]
    [InlineData("later-invocation")]
    [InlineData("later-task")]
    public async Task Invalid_source_cannot_spend_allowance(string reason)
    {
        await using var s = Open();
        await s.InitializeAsync();
        var run = await Run(s);
        if (reason == "late-completion") await s.SetTaskStateAsync(run, 1, TaskState.Running);
        var source = await Fail(s, run, status: reason switch { "timeout" => FinalVerificationOutcome.TimedOut,
            "cancelled" => FinalVerificationOutcome.Cancelled, _ => FinalVerificationOutcome.Failed },
            name: reason == "wrong-command" ? "other" : "suite", skipFirst: reason == "missing-build",
            end: reason == "stopped-execution" ? ExecutionState.Stopped : ExecutionState.Failed);
        if (reason == "late-completion") await s.SetTaskDoneAsync(run, 1, "A", []);
        if (reason == "wrong-run") run = await Run(s);
        if (reason == "later-invocation") await Fail(s, run);
        if (reason == "later-task")
        {
            var added = Assert.Single(await s.AddTasksAsync(run, 1, [new("accepted later", "", [], [])]));
            await s.SetTaskDoneAsync(run, added.Number, "A", []); // same plan and SHA, but a different boundary
        }
        if (reason == "stopped-run") await s.SetRunStateAsync(run, RunState.Stopped);
        var count = (await s.ListTasksAsync(run)).Count;
        var result = await s.AllocateAutomaticFinalSuiteRepairAsync(run, reason == "wrong-plan" ? 2 : 1, reason == "wrong-sha" ? "B" : "A", source.Invocation, 1, Repair);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.InvalidSource, result.Status);
        Assert.Equal(count, (await s.ListTasksAsync(run)).Count);
        Assert.DoesNotContain(await s.ListExecutionsAsync(run), e => e.Stage == Stage);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Returning_to_same_run_state_and_sha_does_not_revive_a_failure(bool requeue)
    {
        long run, stale;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            stale = (await Fail(s, run)).Invocation;
            if (requeue)
            {
                await s.SetRunStateAsync(run, RunState.Failed);
                await s.SetRunStateAsync(run, RunState.Queued);
                await s.SetRunStateAsync(run, RunState.Running);
            }
            else
            {
                await s.SetRunCommitAsync(run, "B", []);
                await s.SetRunCommitAsync(run, "A", []);
            }
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var rejected = await reopened.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", stale, 1, Repair);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.InvalidSource, rejected.Status);
        Assert.Single(await reopened.ListTasksAsync(run));
        Assert.DoesNotContain(await reopened.ListExecutionsAsync(run), e => e.Stage == Stage);

        var fresh = await Fail(reopened, run);
        var accepted = await reopened.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", fresh.Invocation, 1, Repair);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated, accepted.Status);
    }

    [Fact]
    public async Task Upgrade_preserves_old_failures_without_manufacturing_an_eligible_boundary()
    {
        long run, oldInvocation;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            // Restore the published v29 layout, then record the failure without any v30 triggers.
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DROP TRIGGER final_suite_capture_boundary; DROP TRIGGER final_suite_invalidate_run;
                DROP TRIGGER final_suite_invalidate_insert;
                DROP TRIGGER final_suite_invalidate_update; DROP TRIGGER final_suite_invalidate_delete;
                DROP TABLE final_suite_task_boundaries; PRAGMA user_version=29;
                """;
            await cmd.ExecuteNonQueryAsync();
            run = await Run(s);
            oldInvocation = (await Fail(s, run)).Invocation;
        }
        await using var upgraded = Open();
        await upgraded.InitializeAsync();
        Assert.Equal(AutomaticFinalSuiteRepairStatus.InvalidSource,
            (await upgraded.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", oldInvocation, 1, Repair)).Status);
        var old = Assert.Single(await upgraded.ListFinalVerificationsAsync(run));
        Assert.Equal(FinalVerificationOutcome.Failed, old.Outcomes.Last().Outcome);
        var fresh = await Fail(upgraded, run);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated,
            (await upgraded.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", fresh.Invocation, 1, Repair)).Status);
    }

    [Fact]
    public async Task Audit_write_failure_rolls_back_task_and_allowance()
    {
        await using var s = Open();
        await s.InitializeAsync();
        var run = await Run(s);
        var source = await Fail(s, run);
        using var conn = new SqliteConnection($"Data Source={Database}");
        await conn.OpenAsync();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"CREATE TRIGGER reject_audit BEFORE INSERT ON output_events WHEN NEW.kind='{Stage}' BEGIN SELECT RAISE(ABORT,'audit refused'); END";
        await cmd.ExecuteNonQueryAsync();
        Task<AutomaticFinalSuiteRepairResult> Allocate() => s.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", source.Invocation, 1, Repair);
        await Assert.ThrowsAsync<SqliteException>(Allocate);
        Assert.Single(await s.ListTasksAsync(run));
        Assert.DoesNotContain(await s.ListExecutionsAsync(run), e => e.Stage == Stage);
        cmd.CommandText = "DROP TRIGGER reject_audit";
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated, (await Allocate()).Status);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        dir.Delete(true);
        return ValueTask.CompletedTask;
    }
}
