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

    [Theory]
    [InlineData(true, "normal")]
    [InlineData(false, "normal")]
    [InlineData(true, "invalid-name")]
    [InlineData(true, "timed-out-sibling")]
    public async Task Upgrade_scopes_legacy_evidence_to_the_failed_outcome(bool privateTable, string layout)
    {
        long invocation, execution;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            (invocation, execution) = await Fail(s, await Run(s));
            await s.AppendOutputAsync(execution, "test-impact-misses", layout == "invalid-name"
                ? """{"selected":["T.M","\uD800"]}""" : privateTable
                ? """{"selected":[],"trimmed":[],"unselected":["T.M"]}"""
                : """{"selected":[],"trimmed":[],"unselected":["T.M"],"commandDiagnostic":["actual: violet"]}""");
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE final_command_repair_inputs; PRAGMA user_version=30;";
            if (privateTable)
            {
                cmd.CommandText += """
                    CREATE TABLE final_verification_failure_excerpts(invocation_id INTEGER, position INTEGER, lines_json TEXT);
                    INSERT INTO final_verification_failure_excerpts VALUES ($id,1,'["actual: violet"]');
                    """;
                cmd.Parameters.AddWithValue("$id", invocation);
                if (layout == "timed-out-sibling")
                    cmd.CommandText += "UPDATE final_verification_outcomes SET outcome='TimedOut',exit_code=NULL WHERE invocation_id=$id AND position=0";
            }
            await cmd.ExecuteNonQueryAsync();
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var input = await reopened.ReadFinalCommandEvidenceAsync(invocation, 1);
        Assert.Equal(["actual: violet"], input!.Diagnostic);
        Assert.Equal(layout == "normal" ? new[] { "T.M" } : [], input.FailedTests);
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(invocation, 0));
        Assert.DoesNotContain("commandDiagnostic", Assert.Single(await reopened.ListOutputAsync(execution)).Text);
    }

    [Theory]
    [InlineData("duplicate-field")]
    [InlineData("two-reports")]
    [InlineData("two-failures")]
    [InlineData("timed-out-sibling")]
    [InlineData("oversize")]
    public async Task Upgrade_scrubs_but_does_not_attribute_invalid_or_ambiguous_embedded_evidence(string reason)
    {
        long invocation, execution;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            (invocation, execution) = await Fail(s, await Run(s));
            var diagnostic = reason == "oversize" ? new string('x', 2001) : "one";
            var report = "{\"selected\":[],\"commandDiagnostic\":[\"" + diagnostic + "\"]" +
                (reason == "duplicate-field" ? ",\"commandDiagnostic\":[\"other\"]}" : "}");
            await s.AppendOutputAsync(execution, "test-impact-misses", report);
            if (reason == "two-reports") await s.AppendOutputAsync(execution, "test-impact-misses", report);
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE final_command_repair_inputs; PRAGMA user_version=30;";
            if (reason is "two-failures" or "timed-out-sibling")
            {
                cmd.CommandText += "UPDATE final_verification_outcomes SET outcome=$state,exit_code=$exit WHERE invocation_id=$id AND position=0";
                cmd.Parameters.AddWithValue("$state", reason == "two-failures" ? "Failed" : "TimedOut");
                cmd.Parameters.AddWithValue("$exit", reason == "two-failures" ? 2 : DBNull.Value);
                cmd.Parameters.AddWithValue("$id", invocation);
            }
            await cmd.ExecuteNonQueryAsync();
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(invocation, 0));
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(invocation, 1));
        Assert.All(await reopened.ListOutputAsync(execution), e => Assert.Equal("{\"selected\":[]}", e.Text));
    }

    [Fact]
    public async Task Upgrade_scrubs_a_truncated_event_without_shadowing_the_previous_readable_report()
    {
        long execution, invocation;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            (invocation, execution) = await Fail(s, await Run(s));
            await s.AppendOutputAsync(execution, "test-impact-misses", """{"selected":[],"trimmed":[],"unselected":["T.M"]}""");
            await s.AppendOutputAsync(execution, "test-impact-misses", """{"commandDiagnostic":["private marker"]""");
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE final_command_repair_inputs; PRAGMA user_version=30";
            await cmd.ExecuteNonQueryAsync();
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var events = await reopened.ListOutputAsync(execution);
        Assert.Equal(2, events.Count);
        Assert.DoesNotContain(events, e => e.Text.Contains("private marker"));
        var latestReadable = events.Select(e => FinalRunMisses.Read(e.Text)).LastOrDefault(r => r is not null);
        Assert.Equal(["T.M"], latestReadable!.Unselected);
        Assert.Null(FinalRunMisses.Read(events.Last().Text));
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(invocation, 1));
    }

    [Theory]
    [InlineData("passed")]
    [InlineData("no-exit")]
    [InlineData("zero-exit")]
    [InlineData("too-many-lines")]
    [InlineData("too-long")]
    [InlineData("multiline")]
    public async Task Rejects_invalid_evidence_without_an_outcome(string reason)
    {
        await using var s = Open();
        await s.InitializeAsync();
        var run = await Run(s);
        var e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
        var id = await s.StartFinalVerificationAsync(run, "A", e.Id);
        var outcome = new FinalVerificationCommandOutcome(0, "build",
            reason == "passed" ? FinalVerificationOutcome.Passed : FinalVerificationOutcome.Failed,
            reason == "no-exit" ? null : reason is "passed" or "zero-exit" ? 0 : 1, TimeSpan.Zero);
        string[] lines = reason switch { "too-many-lines" => [.. Enumerable.Repeat("x", 101)],
            "too-long" => [new string('x', 2001)], "multiline" => ["a\nb"], _ => ["error"] };
        await Assert.ThrowsAsync<ArgumentException>(() => s.AddFinalVerificationOutcomeAsync(id, outcome, new(lines, false, [])));
        Assert.Empty(Assert.Single(await s.ListFinalVerificationsAsync(run)).Outcomes);
        Assert.Null(await s.ReadFinalCommandEvidenceAsync(id, 0));
    }

    [Fact]
    public async Task Failure_input_and_outcome_are_one_write_and_empty_is_not_missing_after_reopen()
    {
        long invocation, later;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            var run = await Run(s);
            var e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
            invocation = await s.StartFinalVerificationAsync(run, "A", e.Id);
            var failure = new FinalVerificationCommandOutcome(1, "suite", FinalVerificationOutcome.Failed, 1, TimeSpan.Zero);
            var silent = new FinalCommandEvidence([], false, []);
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_input BEFORE INSERT ON final_command_repair_inputs BEGIN SELECT RAISE(ABORT,'input refused'); END";
            await cmd.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<SqliteException>(() => s.AddFinalVerificationOutcomeAsync(invocation, failure, silent));
            Assert.Empty(Assert.Single(await s.ListFinalVerificationsAsync(run)).Outcomes);
            cmd.CommandText = "DROP TRIGGER reject_input";
            await cmd.ExecuteNonQueryAsync();
            await s.AddFinalVerificationOutcomeAsync(invocation, failure, silent);
            await s.FinishExecutionAsync(e.Id, ExecutionState.Failed, 0, 0, "suite failed");
            e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
            later = await s.StartFinalVerificationAsync(run, "B", e.Id);
            await s.AddFinalVerificationOutcomeAsync(later, failure, new(["actual: later"], false, ["Later.Check"]));
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        Assert.Empty((await reopened.ReadFinalCommandEvidenceAsync(invocation, 1))!.Diagnostic);
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(invocation, 0));
        var next = await reopened.ReadFinalCommandEvidenceAsync(later, 1);
        Assert.Equal(["actual: later"], next!.Diagnostic);
        Assert.Equal(["Later.Check"], next.FailedTests);
        Assert.Null(await reopened.ReadFinalCommandEvidenceAsync(later, 0));
    }

    [Fact]
    public async Task V31_console_is_not_backfilled_and_new_silence_is_atomic_and_keyed()
    {
        long run, oldId, newId;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            var (id, execution) = await Fail(s, run);
            oldId = id;
            await s.AppendOutputAsync(execution, "verify", "unattributable old line");
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE final_command_console_spans; PRAGMA user_version=31;";
            await cmd.ExecuteNonQueryAsync();
        }
        await using (var s = Open())
        {
            await s.InitializeAsync();
            Assert.Null(await s.ReadFinalConsoleSpanAsync(oldId, 1));
            var e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
            newId = await s.StartFinalVerificationAsync(run, "B", e.Id);
            var failure = new FinalVerificationCommandOutcome(1, "suite", FinalVerificationOutcome.Failed, 1, TimeSpan.Zero);
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_span BEFORE INSERT ON final_command_console_spans BEGIN SELECT RAISE(ABORT,'span refused'); END";
            await cmd.ExecuteNonQueryAsync();
            await Assert.ThrowsAsync<SqliteException>(() => s.AddFinalVerificationOutcomeAsync(newId, failure, console: new(0, 0, 0)));
            Assert.Empty((await s.ListFinalVerificationsAsync(run)).Single(i => i.Id == newId).Outcomes);
            cmd.CommandText = "DROP TRIGGER reject_span";
            await cmd.ExecuteNonQueryAsync();
            await s.AddFinalVerificationOutcomeAsync(newId, failure, console: new(0, 0, 0));
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        Assert.Null(await reopened.ReadFinalConsoleSpanAsync(oldId, 1));
        Assert.Null(await reopened.ReadFinalConsoleSpanAsync(newId, 0));
        Assert.Equal(new FinalConsoleSpan(0, 0, 0), await reopened.ReadFinalConsoleSpanAsync(newId, 1));
    }

    [Fact]
    public async Task Verification_retry_reservation_survives_a_crash_and_rejects_competing_or_stale_claims()
    {
        long run, first;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            first = (await Fail(s, run)).Invocation;
            using var conn = new SqliteConnection($"Data Source={Database}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE final_verification_retries"; // pre-installation layout
            await cmd.ExecuteNonQueryAsync();
        }

        await using (var one = Open())
        await using (var two = Open())
        {
            await one.InitializeAsync();
            await two.InitializeAsync();
            Assert.Null(Assert.Single(await one.ListFinalVerificationsAsync(run)).RetryOf);
            var stale = await one.AddExecutionAsync(run, "final-verification", "factory", "");
            await Assert.ThrowsAsync<InvalidOperationException>(() => one.StartFinalVerificationAsync(run, "B", stale.Id, first));
            Assert.Single(await one.ListFinalVerificationsAsync(run));
            var a = await one.AddExecutionAsync(run, "final-verification", "factory", "");
            var b = await two.AddExecutionAsync(run, "final-verification", "factory", "");
            async Task<bool> Claim(SqliteRunStore store, long execution)
            {
                try { await store.StartFinalVerificationAsync(run, "A", execution, first); return true; }
                catch (InvalidOperationException) { return false; }
            }
            var claims = await Task.WhenAll(Task.Run(() => Claim(one, a.Id)), Task.Run(() => Claim(two, b.Id)));
            Assert.Single(claims, won => won);
        }

        await using var reopened = Open();
        await reopened.InitializeAsync();
        await reopened.FailInterruptedRunsAsync("factory interrupted");
        var attempts = await reopened.ListFinalVerificationsAsync(run);
        Assert.Equal(2, attempts.Count);
        Assert.Equal(first, attempts[1].RetryOf);
        Assert.Empty(attempts[1].Outcomes);
        Assert.Null(await reopened.FindFinalVerificationPassAsync(run, "A"));
        await reopened.SetRunStateAsync(run, RunState.Queued);
        await reopened.SetRunStateAsync(run, RunState.Running);
        var later = await Fail(reopened, run);
        var extra = await reopened.AddExecutionAsync(run, "final-verification", "factory", "");
        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.StartFinalVerificationAsync(run, "A", extra.Id, later.Invocation));
        Assert.Equal(3, (await reopened.ListFinalVerificationsAsync(run)).Count);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated,
            (await reopened.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "A", later.Invocation, 1, Repair)).Status);
    }

    [Fact]
    public async Task Returning_to_a_previously_passing_sha_requires_a_new_pass_after_allocation_and_reopen()
    {
        static async Task Pass(SqliteRunStore s, long run)
        {
            var e = await s.AddExecutionAsync(run, "final-verification", "factory", "");
            var invocation = await s.StartFinalVerificationAsync(run, "A", e.Id);
            await s.AddFinalVerificationOutcomeAsync(invocation, new(0, "build", FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
            await s.AddFinalVerificationOutcomeAsync(invocation, new(1, "suite", FinalVerificationOutcome.Passed, 0, TimeSpan.Zero));
            await s.CompleteFinalVerificationAsync(invocation);
            await s.FinishExecutionAsync(e.Id, ExecutionState.Succeeded, 0, 0, null);
        }
        long run;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            await Pass(s, run);
            Assert.NotNull(await s.FindFinalVerificationPassAsync(run, "A"));
            await s.SetRunCommitAsync(run, "B", []);
            var failure = await Fail(s, run, "B");
            var allocated = await s.AllocateAutomaticFinalSuiteRepairAsync(run, 1, "B", failure.Invocation, 1, Repair);
            Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated, allocated.Status);
            await s.SetTaskDoneAsync(run, allocated.TaskNumber!.Value, "A", []);
            await s.SetRunCommitAsync(run, "A", []);
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        Assert.Null(await reopened.FindFinalVerificationPassAsync(run, "A"));
        await Pass(reopened, run);
        Assert.Equal((await reopened.ListFinalVerificationsAsync(run)).Last().Id, (await reopened.FindFinalVerificationPassAsync(run, "A"))!.Id);
    }

    [Fact]
    public async Task Capacity_counts_carried_completed_work_and_refusal_preserves_the_allocation_boundary()
    {
        long run, invocation;
        await using (var s = Open())
        {
            await s.InitializeAsync();
            run = await Run(s);
            await s.AddTasksAsync(run, 2, [new("remaining task", "", [], [])]);
            await s.SetTaskDoneAsync(run, 2, "B", []);
            await s.SetRunCommitAsync(run, "B", []);
            (invocation, _) = await Fail(s, run, "B");
            var denied = await s.AllocateAutomaticFinalSuiteRepairAsync(run, 2, "B", invocation, 1, Repair, 2, default);
            Assert.Equal(AutomaticFinalSuiteRepairStatus.PlanAtCapacity, denied.Status);
            Assert.Equal(2, (await s.ListTasksAsync(run)).Count);
            Assert.DoesNotContain(await s.ListExecutionsAsync(run), e => e.Stage == Stage);
        }
        await using var reopened = Open();
        await reopened.InitializeAsync();
        var result = await reopened.AllocateAutomaticFinalSuiteRepairAsync(run, 2, "B", invocation, 1, Repair, 3, default);
        Assert.Equal(AutomaticFinalSuiteRepairStatus.Allocated, result.Status);
        Assert.Single(await reopened.ListExecutionsAsync(run), e => e.Stage == Stage);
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
                DROP TABLE final_command_repair_inputs; DROP TABLE final_suite_task_boundaries; PRAGMA user_version=29;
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
