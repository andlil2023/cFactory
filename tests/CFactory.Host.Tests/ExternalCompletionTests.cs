using System.Net;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using static CFactory.Core.ExternalCompletionWriteResult;

namespace CFactory.Host.Tests;

public sealed class ExternalCompletionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cf-external-completion-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private string Database => Path.Combine(_directory, "runs.db");
    private SqliteRunStore Store() => new(Database, _time);

    [Fact]
    public async Task Api_requires_explicit_state_and_a_text_note_and_distinguishes_missing_from_ineligible_runs()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var eligible = await ApiTests.SeedFailedRepoRunAsync(factory);
        var succeeded = await ApiTests.SeedSucceededRepoRunAsync(factory);
        var local = await factory.SeedRunAsync(RunState.Stopped);
        var path = ReportPath(eligible.Id);
        Assert.False((await ReadReportAsync(factory, eligible.Id)).Reported);
        using var first = await factory.Http.PostAsJsonAsync(path, new { reported = true });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var initial = Assert.Single((await ReadReportAsync(factory, eligible.Id)).Revisions);
        Assert.True(initial.Reported);
        Assert.Null(initial.Note);
        foreach (var body in new[]
        {
            "null", "{}", "{\"reported\":null}", "{\"reported\":\"reported\"}", "{\"reported\":1}",
            "{\"reported\":true,\"note\":{}}", "{\"reported\":true,\"note\":42}", "{\"reported\":false,\"note\":\" \"}",
            "{\"reported\":",
        })
        {
            using var json = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await factory.Http.PostAsync(path, json);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
        using var noBody = await factory.Http.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.BadRequest, noBody.StatusCode);

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(new ExternalCompletionRequest(false)),
        };
        crossSite.Headers.Add("Origin", "https://example.test");
        using var denied = await factory.Http.SendAsync(crossSite);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        await AssertWriteAsync(factory, eligible.Id, new(true, ""), HttpStatusCode.OK);
        using var explicitNull = new StringContent("{\"reported\":true,\"note\":null}", Encoding.UTF8, "application/json");
        using var equivalent = await factory.Http.PostAsync(path, explicitNull);
        Assert.Equal(HttpStatusCode.OK, equivalent.StatusCode);
        Assert.Equal(initial, Assert.Single((await ReadReportAsync(factory, eligible.Id)).Revisions));

        await AssertWriteAsync(factory, succeeded.Id, new(false), HttpStatusCode.Conflict);
        await AssertWriteAsync(factory, local.Id, new(true), HttpStatusCode.Conflict);
        await AssertWriteAsync(factory, 999, new(true), HttpStatusCode.NotFound);
        using var missing = await factory.Http.GetAsync(ReportPath(999));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Empty((await ReadReportAsync(factory, succeeded.Id)).Revisions);
        Assert.Empty((await ReadReportAsync(factory, local.Id)).Revisions);
    }

    [Fact]
    public async Task Api_attestation_leaves_factory_evidence_untouched_and_survives_a_successful_retry()
    {
        var runner = new FakeAgentRunner();
        var commands = new FakeCommandRunner();
        var notifier = new CountingNotifier();
        var repos = new Dictionary<string, RepoConfig>
        {
            ["repo"] = new() { Path = "repository", Review = false, Investigate = false },
        };
        await using var factory = await TestFactory.StartAsync(runner, repos: repos, commands: commands, notifiers: _ => [notifier]);
        var worktree = Path.Combine(factory.Directory, "retained");
        Directory.CreateDirectory(worktree);
        var marker = Path.Combine(worktree, "keep.txt");
        await File.WriteAllTextAsync(marker, "existing work");
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo", repoPath: repos["repo"].Path,
            branch: "cfactory/retained", worktreePath: worktree, failureReason: "interrupted after task");
        var id = run.Id;
        await ReliabilityReportTests.SetFinishAsync(factory, id, new DateTimeOffset(2020, 12, 31, 12, 0, 0, TimeSpan.Zero));
        var store = factory.Store;
        await store.AddTasksAsync(id, 1, [new("Task", "Description", ["AC1"], ["src"])]);
        await store.SetTaskDoneAsync(id, 1, "commit", ["old.cs"], 10, 2);
        var execution = await store.AddExecutionAsync(id, "implement", "implement", "model", task: 1);
        await store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 11, 22, null);
        await store.AppendOutputAsync(execution.Id, "text", "original output");
        await store.ReplaceVerifyResultsAsync(id, [new("test", true, 0, TimeSpan.FromSeconds(2))]);
        await store.AddInterventionAsync(id, "stop");
        async Task<string> SnapshotAsync() => JsonSerializer.Serialize(new
        {
            Run = await store.GetRunAsync(id), Tasks = await store.ListTasksAsync(id),
            Executions = await store.ListExecutionsAsync(id), Output = await store.ListOutputAsync(execution.Id),
            Verification = await store.ListVerifyResultsAsync(id), Interventions = await store.ListInterventionsAsync(id),
        });
        var before = await SnapshotAsync();

        const string note = " <b>https://example.test/evidence</b>\r\n\0é ";
        const string correction = " <b>https://example.test/Evidence</b>\r\n\0é ";
        var report = new ExternalCompletionRequest(true, note);
        await AssertWriteAsync(factory, id, report, HttpStatusCode.OK);
        await AssertWriteAsync(factory, id, new(true, correction), HttpStatusCode.OK);
        await AssertWriteAsync(factory, id, new(false, ""), HttpStatusCode.OK);
        var withdrawn = await ReadReportAsync(factory, id);
        Assert.False(withdrawn.Reported);
        Assert.Null(withdrawn.Revisions[^1].Note);
        Assert.Equal(0, (await ReliabilityReportTests.ReadAsync(factory)).Total.Reported);
        await AssertWriteAsync(factory, id, report, HttpStatusCode.OK);
        var saved = await ReadReportAsync(factory, id);
        Assert.Equal(id, saved.RunId);
        Assert.True(saved.Reported);
        Assert.Equal(new[] { note, correction, null, note }, saved.Revisions.Select(r => r.Note));
        Assert.Equal(new[] { true, true, false, true }, saved.Revisions.Select(r => r.Reported));
        Assert.True(saved.Revisions.Zip(saved.Revisions.Skip(1)).All(pair => pair.First.Id < pair.Second.Id));
        Assert.All(saved.Revisions, r => Assert.Equal(TimeSpan.Zero, r.CreatedAt.Offset));
        Assert.Equal(before, await SnapshotAsync());
        Assert.Empty(factory.Workspaces.Calls);
        Assert.Empty(commands.Requests);
        Assert.False(runner.Started.IsCompleted);
        Assert.Equal(0, notifier.Calls);
        Assert.Equal("existing work", await File.ReadAllTextAsync(marker));

        var stoppedReport = await ReliabilityReportTests.ReadAsync(factory);
        var stoppedWeek = Assert.Single(stoppedReport.Weeks);
        Assert.Equal((2020, 53), (stoppedWeek.IsoYear, stoppedWeek.IsoWeek));
        var markTime = saved.Revisions[^1].CreatedAt.UtcDateTime;
        Assert.NotEqual((System.Globalization.ISOWeek.GetYear(markTime), System.Globalization.ISOWeek.GetWeekOfYear(markTime)),
            (stoppedWeek.IsoYear, stoppedWeek.IsoWeek));
        Assert.Equal(stoppedReport.Total, stoppedWeek.Outcomes);
        Assert.Equal(1, stoppedReport.Total.Runs);
        Assert.Equal(1, stoppedReport.Total.Stopped);
        Assert.Equal(1, stoppedReport.Total.Reported);
        Assert.Null(stoppedReport.Total.SuccessRate.Value);

        using var retry = await factory.Http.PostAsync($"/api/runs/{id}/retry", null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal(id, (await retry.Content.ReadFromJsonAsync<RunDto>())!.Id);
        var finished = await Poll.UntilAsync(() => store.GetRunAsync(id), r => r?.State == RunState.Succeeded);
        Assert.NotNull(finished);
        Assert.Equal(RunState.Succeeded, finished.State);
        await AssertWriteAsync(factory, id, report, HttpStatusCode.Conflict);
        await AssertWriteAsync(factory, id, new(false), HttpStatusCode.Conflict);
        var retained = await ReadReportAsync(factory, id);
        Assert.True(retained.Reported);
        Assert.Equal(saved.Revisions.ToArray(), retained.Revisions.ToArray());
        Assert.Equal(["stop", "retry"], await ApiTests.InterventionKindsAsync(factory, id));

        var retriedReport = await ReliabilityReportTests.ReadAsync(factory);
        var retriedWeek = Assert.Single(retriedReport.Weeks);
        var retryFinish = finished.FinishedAt!.Value.UtcDateTime;
        Assert.Equal((System.Globalization.ISOWeek.GetYear(retryFinish), System.Globalization.ISOWeek.GetWeekOfYear(retryFinish)),
            (retriedWeek.IsoYear, retriedWeek.IsoWeek));
        Assert.Equal(new ReliabilityOutcomesDto(1, 1, 0, 0, 0, 1, new(1, 1, 1, "runs", 0)), retriedReport.Total);
        Assert.Equal(retriedReport.Total, retriedWeek.Outcomes);
    }

    private static string ReportPath(long id) => $"/api/runs/{id}/external-completion";

    private static async Task<ExternalCompletionHistoryDto> ReadReportAsync(TestFactory factory, long id) =>
        (await factory.Http.GetFromJsonAsync<ExternalCompletionHistoryDto>(ReportPath(id)))!;

    private static async Task AssertWriteAsync(TestFactory factory, long id, ExternalCompletionRequest request, HttpStatusCode expected)
    {
        using var response = await factory.Http.PostAsJsonAsync(ReportPath(id), request);
        Assert.Equal(expected, response.StatusCode);
    }

    private sealed class CountingNotifier : IRunNotifier
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public Task RunChangedAsync(Run run) => Count();
        public Task ExecutionChangedAsync(AgentExecution execution) => Count();
        public Task OutputAppendedAsync(long runId, OutputEvent output) => Count();
        private Task Count() { Interlocked.Increment(ref _calls); return Task.CompletedTask; }
    }

    [Theory]
    [InlineData(0)] // fresh
    [InlineData(24)]
    [InlineData(25)] // published PR preview with reports but no enrollment table
    [InlineData(27)] // main before attestation
    public async Task Fresh_and_upgraded_stores_preserve_operational_evidence_and_existing_reports(int fromVersion)
    {
        await using var store = Store();
        await store.InitializeAsync();
        var run = await AddRunAsync(store);
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.AddTasksAsync(run.Id, 1, [new TaskDraft("Task", "Description", ["AC1"], ["src"])]);
        await store.SetTaskDoneAsync(run.Id, 1, "commit", ["old.cs"], 10, 2);
        await store.SetRunPullRequestAsync(run.Id, 123, "https://example.test/pr/123");
        await store.UpsertPrOutcomeAsync(new PrOutcome(run.Id, "completed", _time.GetUtcNow(), _time.GetUtcNow(),
            true, 0, 0, 0, null, true, _time.GetUtcNow()));
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "agent", "no-changes", "failure", "details", []));
        await store.SetRunStateAsync(run.Id, RunState.Failed, "failed after task completed");
        var existing = await EvidenceAsync(store, run.Id);

        ExternalCompletionRevision? preview = null;
        if (fromVersion == 25)
        {
            await store.SetExternalCompletionAsync(run.Id, new(true, "preview report"));
            preview = Assert.Single((await HistoryAsync(store, run.Id)).Revisions);
        }
        if (fromVersion is 24 or 27) await ExecuteAsync("DROP TABLE external_completion_revisions;");
        if (fromVersion is 24 or 25)
            await ExecuteAsync("ALTER TABLE tasks DROP COLUMN assigned_blockers; DROP TABLE final_verification_outcomes; DROP TABLE final_verification_invocations; DROP TABLE final_verification_enrollments; DROP TABLE pass_history;");
        if (fromVersion != 0) await ExecuteAsync($"ALTER TABLE replans DROP COLUMN limits_json; PRAGMA user_version = {fromVersion};");

        await using var reopened = Store();
        for (var i = 0; i < 2; i++)
        {
            await reopened.InitializeAsync();
            Assert.Equal(31L, await UserVersionAsync());
            var history = await HistoryAsync(reopened, run.Id);
            Assert.Equal(preview is not null, history.Reported);
            Assert.Equal(preview, history.Latest);
            if (preview is null) Assert.Empty(history.Revisions);
            else Assert.Equal(preview, Assert.Single(history.Revisions));
            Assert.Equal(existing, await EvidenceAsync(reopened, run.Id));
        }
    }

    [Fact]
    public async Task Concurrent_duplicate_correction_withdrawal_and_readd_persist_four_ordered_revisions_through_retry()
    {
        // Treat reference-looking text as opaque data, including case, whitespace and embedded NUL.
        const string note = " <Evidence> \r\n\0é ";
        const string correction = " <evidence> \r\n\0é ";
        var report = new ExternalCompletionIntent(true, note);
        var firstClock = new PausedClock(_time);
        long id;
        ExternalCompletionRevision[] saved;
        await using (var first = new SqliteRunStore(Database, firstClock))
        await using (var second = Store())
        {
            await first.InitializeAsync();
            await second.InitializeAsync();
            id = (await AddRunAsync(first)).Id;
            await first.SetRunStateAsync(id, RunState.Stopped);
            var before = await EvidenceAsync(first, id);
            Assert.Equal(Unchanged, await first.SetExternalCompletionAsync(id, new(false, "")));
            Assert.Empty((await HistoryAsync(first, id)).Revisions);

            _time.Advance(TimeSpan.FromDays(7));
            var at = _time.GetUtcNow();
            await AssertOverlappingReportsAsync(first, firstClock, second, id, report);
            var initial = Assert.Single((await HistoryAsync(first, id)).Revisions);
            AssertRevision(initial, true, note, at);

            _time.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(Unchanged, await second.SetExternalCompletionAsync(id, report));
            Assert.Equal(initial, Assert.Single((await HistoryAsync(second, id)).Revisions));
            Assert.Equal(Changed, await second.SetExternalCompletionAsync(id, new(true, correction)));
            AssertRevision((await HistoryAsync(first, id)).Latest!, true, correction, _time.GetUtcNow());

            // Same timestamp as the correction: revision ID, not time, determines the latest state.
            Assert.Equal(Changed, await first.SetExternalCompletionAsync(id, new(false)));
            var withdrawn = await HistoryAsync(second, id);
            Assert.False(withdrawn.Reported);
            AssertRevision(withdrawn.Latest!, false, null, _time.GetUtcNow());
            _time.Advance(TimeSpan.FromMinutes(1));
            Assert.Equal(Unchanged, await second.SetExternalCompletionAsync(id, new(false, "")));
            Assert.Equal(withdrawn.Latest, (await HistoryAsync(first, id)).Latest);

            Assert.Equal(Changed, await second.SetExternalCompletionAsync(id, report));
            var current = await HistoryAsync(first, id);
            Assert.True(current.Reported);
            AssertRevision(current.Latest!, true, note, _time.GetUtcNow());
            saved = current.Revisions.ToArray();
            Assert.Equal(4, saved.Length);
            Assert.Equal(new[] { note, correction, null, note }, saved.Select(x => x.Note));
            Assert.True(saved.Zip(saved.Skip(1)).All(pair => pair.First.Id < pair.Second.Id));
            Assert.Equal(before, await EvidenceAsync(first, id));
            var other = await AddRunAsync(first);
            Assert.Empty((await HistoryAsync(first, other.Id)).Revisions);
            Assert.Empty(await first.ListExecutionsAsync(id));
            Assert.Empty(await first.ListInterventionsAsync(id));
        }

        await using var reopened = Store();
        await reopened.InitializeAsync();
        Assert.Equal(saved, (await HistoryAsync(reopened, id)).Revisions.ToArray());
        // Storage-level retry transitions for the same ID; action dispatch is tested in a later task.
        await reopened.SetRunStateAsync(id, RunState.Queued);
        Assert.Equal(Ineligible, await reopened.SetExternalCompletionAsync(id, report));
        await reopened.SetRunStateAsync(id, RunState.Running);
        await reopened.SetRunStateAsync(id, RunState.Succeeded);
        Assert.Equal(Ineligible, await reopened.SetExternalCompletionAsync(id, report));
        Assert.Equal(Ineligible, await reopened.SetExternalCompletionAsync(id, new(false)));
        var retained = await HistoryAsync(reopened, id);
        Assert.True(retained.Reported);
        Assert.Equal(saved, retained.Revisions.ToArray());
    }

    [Theory]
    [InlineData(RunState.Queued, true, true, Ineligible)]
    [InlineData(RunState.Running, true, true, Ineligible)]
    [InlineData(RunState.Paused, true, true, Ineligible)]
    [InlineData(RunState.Blocked, true, true, Ineligible)]
    [InlineData(RunState.ReviewFailed, true, true, Ineligible)]
    [InlineData(RunState.NeedsClarification, true, true, Ineligible)]
    [InlineData(RunState.Succeeded, true, true, Ineligible)]
    [InlineData(RunState.Failed, true, true, Changed)]
    [InlineData(RunState.Stopped, true, true, Changed)]
    [InlineData(RunState.Failed, false, true, Ineligible)]
    [InlineData(RunState.Stopped, true, false, Ineligible)]
    public async Task Eligibility_requires_repository_finish_and_current_failed_or_stopped_state(
        RunState state, bool repository, bool finish, ExternalCompletionWriteResult expected)
    {
        await using var store = Store();
        await store.InitializeAsync();
        var run = await AddRunAsync(store, repository ? "repo" : null);
        // Seed independent eligibility conditions, including active runs with a retained finish timestamp.
        var finishedAt = finish ? "'2026-01-02T03:04:05.0000000+00:00'" : "NULL";
        await ExecuteAsync($"UPDATE runs SET state = '{state}', finished_at = {finishedAt}");
        Assert.Equal(expected, await store.SetExternalCompletionAsync(run.Id, new(true)));
        Assert.Equal(expected == Changed ? 1 : 0, (await HistoryAsync(store, run.Id)).Revisions.Count);
    }

    [Fact]
    public async Task Missing_run_malformed_intent_and_note_normalization_are_distinct()
    {
        await using var store = Store();
        await store.InitializeAsync();
        Assert.Null(await store.GetExternalCompletionAsync(1));
        Assert.Equal(RunNotFound, await store.SetExternalCompletionAsync(1, new(true)));
        var run = await AddRunAsync(store);
        await store.SetRunStateAsync(run.Id, RunState.Stopped);
        Assert.Equal(InvalidIntent, await store.SetExternalCompletionAsync(run.Id, null));
        Assert.Equal(InvalidIntent, await store.SetExternalCompletionAsync(run.Id, new(null)));
        Assert.Equal(InvalidIntent, await store.SetExternalCompletionAsync(run.Id, new(false, " ")));
        Assert.Empty((await HistoryAsync(store, run.Id)).Revisions);
        Assert.Equal(Changed, await store.SetExternalCompletionAsync(run.Id, new(true, "")));
        Assert.Equal(Unchanged, await store.SetExternalCompletionAsync(run.Id, new(true)));
        AssertRevision(Assert.Single((await HistoryAsync(store, run.Id)).Revisions), true, null, _time.GetUtcNow());
        Assert.Equal(Changed, await store.SetExternalCompletionAsync(run.Id, new(true, " ")));
        AssertRevision((await HistoryAsync(store, run.Id)).Latest!, true, " ", _time.GetUtcNow());
    }

    [Fact]
    public async Task Malformed_unicode_is_rejected_without_replacing_note_text_or_appending_a_revision()
    {
        await using var store = Store();
        await store.InitializeAsync();
        var run = await AddRunAsync(store);
        await store.SetRunStateAsync(run.Id, RunState.Stopped);

        const string valid = "\0\U0001F680\uFFFD";
        Assert.Equal(Changed, await store.SetExternalCompletionAsync(run.Id, new(true, valid)));
        var original = Assert.Single((await HistoryAsync(store, run.Id)).Revisions);
        AssertRevision(original, true, valid, _time.GetUtcNow());

        _time.Advance(TimeSpan.FromMinutes(1));
        foreach (var malformed in new[] { "\0\U0001F680\uD800", "\0\U0001F680\uDC00" })
        {
            Assert.Equal(InvalidIntent, await store.SetExternalCompletionAsync(run.Id, new(true, malformed)));
            Assert.Equal(InvalidIntent, await store.SetExternalCompletionAsync(run.Id, new(true, malformed)));
        }
        Assert.Equal(Unchanged, await store.SetExternalCompletionAsync(run.Id, new(true, valid)));
        Assert.Equal(original, Assert.Single((await HistoryAsync(store, run.Id)).Revisions));
    }

    [Fact]
    public async Task Failed_append_leaves_no_revision_and_releases_the_write_transaction()
    {
        await using var store = Store();
        await store.InitializeAsync();
        var run = await AddRunAsync(store);
        await store.SetRunStateAsync(run.Id, RunState.Stopped);
        await ExecuteAsync("""
            CREATE TRIGGER reject_report AFTER INSERT ON external_completion_revisions
            BEGIN SELECT RAISE(FAIL, 'injected failure'); END;
            """);
        await Assert.ThrowsAsync<SqliteException>(() => store.SetExternalCompletionAsync(run.Id, new(true)));
        Assert.Empty((await HistoryAsync(store, run.Id)).Revisions);
        await ExecuteAsync("DROP TRIGGER reject_report;");
        Assert.Equal(Changed, await store.SetExternalCompletionAsync(run.Id, new(true)));
        Assert.Single((await HistoryAsync(store, run.Id)).Revisions);
    }

    private static readonly TimeSpan OverlapTimeout = TimeSpan.FromSeconds(15);

    private async Task AssertOverlappingReportsAsync(SqliteRunStore first, PausedClock firstClock,
        SqliteRunStore second, long runId, ExternalCompletionIntent report)
    {
        // Use an unpooled second connection so the native callback is confined to this write.
        await using var connection = RawConnection();
        await connection.OpenAsync();
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var retry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BusyCallback onBusy = (_, _) =>
        {
            busy.TrySetResult();
            // Let the same SQLite statement retry only once the first writer has finished.
            return retry.Task.Wait(OverlapTimeout) ? 1 : 0;
        };
        var handle = connection.Handle!.DangerousGetHandle();
        Assert.Equal(0, SetBusyHandler(handle, onBusy, IntPtr.Zero));

        firstClock.Armed = true;
        var firstWrite = Task.Run(() => first.SetExternalCompletionAsync(runId, report));
        Task<ExternalCompletionWriteResult>? secondWrite = null;
        try
        {
            // Timestamp generation occurs inside the first transaction, just before INSERT.
            await firstClock.AtAppend.Task.WaitAsync(OverlapTimeout);
            secondWrite = Task.Run(() => second.SetExternalCompletionAsync(runId, report, connection));
            // Do not release the first writer until SQLite itself observes lock contention.
            await busy.Task.WaitAsync(OverlapTimeout);
        }
        finally
        {
            firstClock.Release.TrySetResult();
            try
            {
                await firstWrite;
            }
            finally
            {
                retry.TrySetResult();
                try
                {
                    if (secondWrite is not null) await secondWrite;
                }
                finally
                {
                    SetBusyHandler(handle, null, IntPtr.Zero);
                    GC.KeepAlive(onBusy);
                }
            }
        }

        Assert.Equal(Changed, await firstWrite);
        Assert.Equal(Unchanged, await secondWrite!);
    }

    private sealed class PausedClock(TimeProvider time) : TimeProvider
    {
        public bool Armed { get; set; }
        public TaskCompletionSource AtAppend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override DateTimeOffset GetUtcNow()
        {
            if (Armed)
            {
                Armed = false;
                AtAppend.TrySetResult();
                Release.Task.WaitAsync(OverlapTimeout + OverlapTimeout).GetAwaiter().GetResult();
            }
            return time.GetUtcNow();
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BusyCallback(IntPtr context, int priorCalls);

    [DllImport("e_sqlite3", EntryPoint = "sqlite3_busy_handler", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SetBusyHandler(IntPtr connection, BusyCallback? callback, IntPtr context);

    private static Task<Run> AddRunAsync(SqliteRunStore store, string? repo = "repo") =>
        store.AddRunAsync("text", "Original run", PbiSnapshot.Create("saved PBI"), repo: repo);

    private static async Task<ExternalCompletionHistory> HistoryAsync(SqliteRunStore store, long id)
    {
        var history = Assert.IsType<ExternalCompletionHistory>(await store.GetExternalCompletionAsync(id));
        Assert.Equal(id, history.RunId);
        return history;
    }

    private static void AssertRevision(ExternalCompletionRevision revision, bool reported, string? note, DateTimeOffset at)
    {
        Assert.Equal(reported, revision.Reported);
        Assert.Equal(note, revision.Note);
        Assert.Equal(at, revision.CreatedAt);
        Assert.Equal(TimeSpan.Zero, revision.CreatedAt.Offset);
    }

    private static async Task<string> EvidenceAsync(SqliteRunStore store, long id) => JsonSerializer.Serialize(new
    {
        Run = await store.GetRunAsync(id),
        Tasks = await store.ListTasksAsync(id),
        Outcome = await store.GetPrOutcomeAsync(id),
        Feedback = await store.ListFeedbackAsync(id)
    });

    private SqliteConnection RawConnection() =>
        new(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());

    private async Task<long> UserVersionAsync()
    {
        await using var conn = RawConnection();
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private async Task ExecuteAsync(string sql)
    {
        await using var conn = RawConnection();
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
