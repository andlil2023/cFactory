using System.Runtime.InteropServices;
using System.Text.Json;
using CFactory.Core;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Fresh_and_v24_stores_start_without_reports_and_preserve_existing_evidence(bool upgrade)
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

        if (upgrade)
            await ExecuteAsync("DROP TABLE external_completion_revisions; PRAGMA user_version = 24;");

        await using var reopened = Store();
        for (var i = 0; i < 2; i++)
        {
            await reopened.InitializeAsync();
            Assert.Equal(25L, await UserVersionAsync());
            var history = await HistoryAsync(reopened, run.Id);
            Assert.False(history.Reported);
            Assert.Null(history.Latest);
            Assert.Empty(history.Revisions);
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
