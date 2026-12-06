using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Storage.Tests;

public sealed class SqliteRunStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cfactory-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero));
    private readonly List<SqliteRunStore> _stores = [];

    private string DbPath => Path.Combine(_dir, "sub", "factory.db");

    private async Task<SqliteRunStore> OpenAsync()
    {
        var store = new SqliteRunStore(DbPath, _time);
        _stores.Add(store);
        await store.InitializeAsync();
        return store;
    }

    public void Dispose()
    {
        foreach (var s in _stores) s.DisposeAsync().AsTask().GetAwaiter().GetResult();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public async Task The_pull_request_is_stored_survives_a_restart_and_is_set_once()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        Assert.Null(run.PullRequestId);

        var updated = await store.SetRunPullRequestAsync(run.Id, 42, "https://dev.azure.com/o/p/_git/r/pullrequest/42");
        Assert.Equal(42, updated.PullRequestId);

        SqliteConnection.ClearAllPools();
        var reopened = await OpenAsync();
        var read = (await reopened.GetRunAsync(run.Id))!;
        Assert.Equal(42, read.PullRequestId);
        Assert.Equal("https://dev.azure.com/o/p/_git/r/pullrequest/42", read.PullRequestUrl);

        await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.SetRunPullRequestAsync(run.Id, 43, "u"));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => reopened.SetRunPullRequestAsync(999, 1, "u"));
    }

    [Fact]
    public async Task Interventions_round_trip_per_run_oldest_first_with_time_and_note()
    {
        var store = await OpenAsync();
        var a = await store.AddRunAsync("text", "A", PbiSnapshot.Create("b"));
        var b = await store.AddRunAsync("text", "B", PbiSnapshot.Create("b"));
        var t1 = _time.GetUtcNow();
        await store.AddInterventionAsync(a.Id, "retry", "try again");
        _time.Advance(TimeSpan.FromMinutes(5));
        var t2 = _time.GetUtcNow();
        await store.AddInterventionAsync(b.Id, "stop");
        _time.Advance(TimeSpan.FromMinutes(5));
        var t3 = _time.GetUtcNow();
        await store.AddInterventionAsync(a.Id, "accept");

        var listed = await store.ListInterventionsAsync(a.Id);

        Assert.Equal([("retry", t1, (string?)"try again"), ("accept", t3, null)], listed.Select(i => (i.Kind, i.At, i.Note)));
        Assert.All(listed, i => Assert.Equal(a.Id, i.RunId));
        var other = Assert.Single(await store.ListInterventionsAsync(b.Id));
        Assert.Equal(("stop", t2, (string?)null), (other.Kind, other.At, other.Note));
        Assert.Empty(await store.ListInterventionsAsync(999));
    }

    [Fact]
    public async Task Reviews_round_trip_oldest_first()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var first = new Review(1, 10, false, "needs work", ["a"],
        [
            new ReviewFinding(RuleSeverity.Must, "a", "x.cs", 3, "p", "f"),
            new ReviewFinding(RuleSeverity.Should, null, null, null, "q", null),
        ]);
        var second = new Review(2, 11, true, "good", ["a", "b"], []);

        await store.AddReviewAsync(run.Id, first);
        await store.AddReviewAsync(run.Id, second);

        var got = await store.ListReviewsAsync(run.Id);
        Assert.Equal(2, got.Count);
        AssertSame(first, got[0]);
        AssertSame(second, got[1]);
        Assert.Equal(_time.GetUtcNow(), got[0].At);
        Assert.Equal(_time.GetUtcNow(), got[1].At);
    }

    private static void AssertSame(Review expected, Review actual)
    {
        Assert.Equal(expected.Attempt, actual.Attempt);
        Assert.Equal(expected.ExecutionId, actual.ExecutionId);
        Assert.Equal(expected.Approved, actual.Approved);
        Assert.Equal(expected.Summary, actual.Summary);
        Assert.Equal(expected.Rules, actual.Rules);
        Assert.Equal(expected.Findings, actual.Findings);
    }

    [Fact]
    public async Task A_run_that_needs_clarification_gets_a_finish_time_and_keeps_its_reason()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run.Id, RunState.Running);

        var got = await store.SetRunStateAsync(run.Id, RunState.NeedsClarification, "Needs clarification: 1 blocking gap.");

        Assert.Equal(RunState.NeedsClarification, got.State);
        Assert.Equal(_time.GetUtcNow(), got.FinishedAt);
        Assert.Equal("Needs clarification: 1 blocking gap.", got.FailureReason);
        var reread = (await store.GetRunAsync(run.Id))!;
        Assert.Equal("Needs clarification: 1 blocking gap.", reread.FailureReason);
        Assert.NotNull(reread.FinishedAt);
    }

    [Theory]
    [InlineData(SpecificationOutcome.Clear)]
    [InlineData(SpecificationOutcome.NeedsClarification)]
    [InlineData(SpecificationOutcome.Proceeded)]
    public async Task A_specification_round_trips(SpecificationOutcome outcome)
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var spec = new Specification(42, outcome, "what it is",
        [
            new Criterion("AC1", "does a thing", "line 3", CriterionCheck.Test, "run the suite",
                new VerificationPlan("boundary", "tests/Existing.cs", "unknown", "integration", "task one")),
            new Criterion("AC2", "looks fine", null, CriterionCheck.Manual, null),
            new Criterion("AC3", "reads well", "line 5", CriterionCheck.Review, "check naming"),
        ],
        [
            new Gap(GapSeverity.Blocking, "AC1", "unclear", "assume yes", true),
            new Gap(GapSeverity.Note, null, "minor", null, false),
            new Gap(GapSeverity.Blocking, null, "open", null, false),
        ],
        [
            new ExpectedArea("src/a", "owns it"),
            new ExpectedArea("src/b", null),
        ]);

        await store.AddSpecificationAsync(run.Id, spec);

        var reopened = await OpenAsync();
        var got = (await reopened.GetSpecificationAsync(run.Id))!;
        Assert.Equal(42, got.ExecutionId);
        Assert.Equal(outcome, got.Outcome);
        Assert.Equal("what it is", got.Summary);
        Assert.Equal(spec.Criteria, got.Criteria);
        Assert.Equal(spec.Gaps, got.Gaps);
        Assert.Equal(spec.Areas, got.Areas);
        Assert.Equal(_time.GetUtcNow(), got.At);
    }

    [Fact]
    public async Task Legacy_specification_json_without_verification_survives_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "legacy",
            [new Criterion("AC1", "must be tested", null, CriterionCheck.Test, "unit test")], [], []));
        await using (var conn = new SqliteConnection($"Data Source={DbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE specifications SET criteria = $criteria WHERE run_id = $run";
            cmd.Parameters.AddWithValue("$criteria", """[{"id":"AC1","text":"must be tested","source":null,"check":"test","how":"unit test"}]""");
            cmd.Parameters.AddWithValue("$run", run.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        var reopened = await OpenAsync();
        var criterion = Assert.Single((await reopened.GetSpecificationAsync(run.Id))!.Criteria);
        Assert.Null(criterion.Verification);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        var block = SpecificationPrompt.Block((await reopened.GetSpecificationAsync(run.Id))!);
        Assert.Contains("\"existingEvidence\": \"unknown\"", block);
        Assert.Contains("unit test", block);
    }

    [Fact]
    public async Task Already_satisfied_completion_is_atomic_and_survives_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1, [new TaskDraft("T", "D", ["AC1"], [])]));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        var item = new SatisfactionEvidence("AC1", "src/a.cs", 1, "behavior", "suite passed");
        var evidence = new SatisfactionRecord(12, "abc123", [item], [item]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAlreadySatisfiedAsync(run.Id, task.Number, evidence));
        Assert.Null(Assert.Single(await store.ListTasksAsync(run.Id)).AlreadySatisfied);
        await store.SetTaskStateAsync(run.Id, task.Number, TaskState.Running);
        await store.SetRunCommitAsync(run.Id, "different", []);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.CompleteAlreadySatisfiedAsync(run.Id, task.Number, evidence));
        await store.SetRunCommitAsync(run.Id, "abc123", []);
        await store.CompleteAlreadySatisfiedAsync(run.Id, task.Number, evidence);
        var reopened = await OpenAsync();
        var read = Assert.Single(await reopened.ListTasksAsync(run.Id));
        Assert.Equal(TaskState.Done, read.State);
        Assert.Null(read.CommitSha);
        Assert.Equal("abc123", read.AlreadySatisfied!.Candidate);
        Assert.Equal(item, Assert.Single(read.AlreadySatisfied.IndependentEvidence));
    }

    [Fact]
    public async Task A_run_without_a_specification_has_none()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        Assert.Null(await store.GetSpecificationAsync(run.Id));
    }

    [Fact]
    public async Task A_second_specification_for_a_run_is_refused()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "first", [], [], []));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            store.AddSpecificationAsync(run.Id, new Specification(2, SpecificationOutcome.Clear, "second", [], [], [])));

        var got = (await store.GetSpecificationAsync(run.Id))!;
        Assert.Equal("first", got.Summary);
        Assert.Equal(1, got.ExecutionId);
    }

    [Fact]
    public async Task A_run_remembers_the_run_it_proceeds_from()
    {
        var store = await OpenAsync();
        var plain = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var proceed = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), proceedsFrom: 4);

        Assert.Null(plain.ProceedsFrom);
        Assert.Equal(4, proceed.ProceedsFrom);
        Assert.Equal(4, (await store.GetRunAsync(proceed.Id))!.ProceedsFrom);
        Assert.Null((await store.GetRunAsync(plain.Id))!.ProceedsFrom);
    }

    [Fact]
    public async Task Interrupted_runs_are_failed_but_a_needs_clarification_run_is_left_alone()
    {
        var store = await OpenAsync();
        var running = await store.AddRunAsync("text", "r", PbiSnapshot.Create("r"));
        var clarify = await store.AddRunAsync("text", "c", PbiSnapshot.Create("c"));
        await store.SetRunStateAsync(running.Id, RunState.Running);
        await store.SetRunStateAsync(clarify.Id, RunState.Running);
        await store.SetRunStateAsync(clarify.Id, RunState.NeedsClarification, "why");

        var n = await store.FailInterruptedRunsAsync("restart");

        Assert.Equal(1, n);
        Assert.Equal(RunState.Failed, (await store.GetRunAsync(running.Id))!.State);
        var c = (await store.GetRunAsync(clarify.Id))!;
        Assert.Equal(RunState.NeedsClarification, c.State);
        Assert.Equal("why", c.FailureReason);
    }

    [Fact]
    public async Task A_run_without_reviews_lists_none()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        Assert.Empty(await store.ListReviewsAsync(run.Id));
    }

    [Fact]
    public async Task A_run_keeps_its_repository()
    {
        var store = await OpenAsync();
        var added = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", @"C:\r");

        var got = await store.GetRunAsync(added.Id);
        Assert.Equal("cfactory", got!.Repo);
        Assert.Equal(@"C:\r", got.RepoPath);
        var listed = (await store.ListRunsAsync()).Single();
        Assert.Equal("cfactory", listed.Repo);
        Assert.Equal(@"C:\r", listed.RepoPath);
    }

    [Fact]
    public async Task A_run_without_a_repository_has_null_fields()
    {
        var store = await OpenAsync();
        var run = await store.GetRunAsync((await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id);

        Assert.Null(run!.Repo);
        Assert.Null(run.RepoPath);
        Assert.Null(run.Branch);
        Assert.Null(run.WorktreePath);
        Assert.Null(run.CommitSha);
        Assert.Null(run.ChangedFiles);
    }

    [Fact]
    public async Task Workspace_commit_and_clear_round_trip()
    {
        var store = await OpenAsync();
        var id = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), "cfactory", @"C:\r")).Id;

        var ws = await store.SetRunWorkspaceAsync(id, "cfactory/run-1", @"C:\w\run-1");
        Assert.Equal("cfactory/run-1", ws.Branch);
        Assert.Equal(@"C:\w\run-1", ws.WorktreePath);

        var committed = await store.SetRunCommitAsync(id, "abc123", ["a.cs", "dir/ö b.cs"]);
        Assert.Equal("abc123", committed.CommitSha);
        Assert.Equal(new[] { "a.cs", "dir/ö b.cs" }, committed.ChangedFiles);

        var cleared = await store.ClearRunWorktreeAsync(id);
        Assert.Null(cleared.WorktreePath);
        Assert.Equal("cfactory/run-1", cleared.Branch);
        Assert.Equal("abc123", cleared.CommitSha);
        Assert.Equal(new[] { "a.cs", "dir/ö b.cs" }, cleared.ChangedFiles);
        Assert.Equal(@"C:\r", cleared.RepoPath);
    }

    [Fact]
    public async Task An_execution_keeps_its_attempt_number()
    {
        var store = await OpenAsync();
        var id = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;

        var first = await store.AddExecutionAsync(id, "implement", "implement", "sonnet");
        var third = await store.AddExecutionAsync(id, "implement", "implement", "sonnet", 3);

        Assert.Equal(1, first.Attempt);
        Assert.Equal(3, third.Attempt);
        Assert.Equal([1, 3], (await store.ListExecutionsAsync(id)).Select(e => e.Attempt));
    }

    [Fact]
    public async Task Feedback_is_appended_and_listed_oldest_first()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        var other = (await store.AddRunAsync("text", "U", PbiSnapshot.Create("c"))).Id;

        await store.AddFeedbackAsync(run, "implement", AttemptFeedback.Create(1, "agent", "r1", "s1", "d1", ["a.cs"]));
        await store.AddFeedbackAsync(run, "other", AttemptFeedback.Create(1, "agent", "r2", "s2", "d2", []));
        await store.AddFeedbackAsync(run, "implement", AttemptFeedback.Create(2, "agent", "r3", "s3", "d3", []));

        var all = await store.ListFeedbackAsync(run);
        Assert.Equal(["r1", "r2", "r3"], all.Select(f => f.Feedback.Reason));
        Assert.Equal(["implement", "other", "implement"], all.Select(f => f.Step));
        Assert.Equal(["a.cs"], all[0].Feedback.ChangedFiles);
        Assert.Equal(2, (await store.ListFeedbackAsync(run, "implement")).Count);
        Assert.Empty(await store.ListFeedbackAsync(other));
    }

    [Fact]
    public async Task Blocked_handoff_ids_survive_storage_independently_of_clipped_details()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        string[] ids = ["R12-B1", "R12-B3"];
        var feedback = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.BlockedHandoffReason,
            "Implement the blocked items", ids[0] + new string('x', AttemptFeedback.MaxDetails), []) with { BlockedIds = ids };
        await store.AddFeedbackAsync(run, "implement", feedback, task: 1);

        var stored = Assert.Single(await store.ListFeedbackAsync(run, "implement", task: 1)).Feedback;
        Assert.DoesNotContain(ids[0], stored.Details);
        Assert.Equal(ids, stored.BlockedIds);
    }

    [Fact]
    public async Task Feedback_for_an_unknown_run_throws()
    {
        var store = await OpenAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() =>
            store.AddFeedbackAsync(99, "implement", AttemptFeedback.Create(1, "agent", "r", "s", "d", [])));
    }

    [Fact]
    public async Task AddRun_returns_queued_run_with_snapshot()
    {
        var store = await OpenAsync();
        var snap = PbiSnapshot.Create("body");
        var run = await store.AddRunAsync("pbi:42", "Title", snap);

        Assert.Equal(RunState.Queued, run.State);
        Assert.True(run.Id > 0);
        Assert.Equal(_time.GetUtcNow(), run.CreatedAt);

        var loaded = await store.GetRunAsync(run.Id);
        Assert.NotNull(loaded);
        Assert.Equal("pbi:42", loaded.Source);
        Assert.Equal("Title", loaded.Title);
        Assert.Equal(snap, loaded.Snapshot);
        Assert.True(loaded.Snapshot.IsIntact());
        Assert.Null(await store.GetRunAsync(9999));
    }

    [Fact]
    public async Task Snapshot_roundtrips_special_text()
    {
        var store = await OpenAsync();
        foreach (var text in new[] { "<div>Åtgärd \"x\"</div>\r\n\tline2", new string('x', 100_000) })
        {
            var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create(text));
            var loaded = await store.GetRunAsync(run.Id);
            Assert.Equal(text, loaded!.Snapshot.Text, StringComparer.Ordinal);
            Assert.True(loaded.Snapshot.IsIntact());
        }
    }

    [Fact]
    public async Task SetRunState_sets_timestamps()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));

        var started = _time.GetUtcNow();
        var running = await store.SetRunStateAsync(run.Id, RunState.Running);
        Assert.Equal(RunState.Running, running.State);
        Assert.Equal(started, running.StartedAt);
        Assert.Null(running.FinishedAt);

        _time.Advance(TimeSpan.FromMinutes(5));
        var done = await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(started, done.StartedAt);
        Assert.Equal(_time.GetUtcNow(), done.FinishedAt);

        var run2 = await store.AddRunAsync("text", "t2", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run2.Id, RunState.Running);
        var failed = await store.SetRunStateAsync(run2.Id, RunState.Failed, "boom");
        Assert.Equal(RunState.Failed, failed.State);
        Assert.Equal("boom", failed.FailureReason);
        Assert.NotNull(failed.FinishedAt);
    }

    [Fact]
    public async Task PauseRun_stores_ResumeAt_and_resume_keeps_StartedAt_and_clears_it()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        var started = _time.GetUtcNow();
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.PauseRunAsync(9, started));

        var at = started.AddHours(2);
        var paused = await store.PauseRunAsync(run.Id, at);
        Assert.Equal(RunState.Paused, paused.State);
        Assert.Equal(at, (await store.GetRunAsync(run.Id))!.ResumeAt);
        Assert.Null(paused.FinishedAt);

        _time.Advance(TimeSpan.FromHours(3));
        var resumed = await store.SetRunStateAsync(run.Id, RunState.Running);
        Assert.Equal(started, resumed.StartedAt);
        Assert.Null(resumed.ResumeAt);

        await store.PauseRunAsync(run.Id, at);
        var stopped = await store.SetRunStateAsync(run.Id, RunState.Stopped);
        Assert.Null(stopped.ResumeAt);
        Assert.NotNull(stopped.FinishedAt);
    }

    [Fact]
    public async Task Pauses_are_recorded_and_closed_when_the_run_leaves_Paused()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        var t0 = _time.GetUtcNow();
        Assert.Empty(await store.ListPausesAsync(run.Id));

        await store.PauseRunAsync(run.Id, t0.AddHours(1));
        _time.Advance(TimeSpan.FromHours(1));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        _time.Advance(TimeSpan.FromMinutes(10));
        await store.PauseRunAsync(run.Id, t0.AddHours(5));
        _time.Advance(TimeSpan.FromHours(2));
        await store.SetRunStateAsync(run.Id, RunState.Stopped);

        var pauses = await store.ListPausesAsync(run.Id);
        Assert.Equal(2, pauses.Count);
        Assert.All(pauses, p => Assert.Equal("usage limit", p.Reason));
        Assert.Equal(t0, pauses[0].PausedAt);
        Assert.Equal(t0.AddHours(1), pauses[0].ResumedAt);
        Assert.Equal(t0.AddHours(1).AddMinutes(10), pauses[1].PausedAt);
        Assert.Equal(t0.AddHours(3).AddMinutes(10), pauses[1].ResumedAt);
    }

    [Fact]
    public async Task Open_pause_stays_open_across_FailInterruptedRuns_until_the_run_leaves_Paused()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        var t0 = _time.GetUtcNow();
        await store.PauseRunAsync(run.Id, t0.AddHours(1));

        await store.FailInterruptedRunsAsync("factory restarted");
        Assert.Null(Assert.Single(await store.ListPausesAsync(run.Id)).ResumedAt);

        _time.Advance(TimeSpan.FromMinutes(30));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        Assert.Equal(t0.AddMinutes(30), Assert.Single(await store.ListPausesAsync(run.Id)).ResumedAt);
    }

    [Fact]
    public async Task FailInterruptedRuns_leaves_a_paused_run_and_its_tasks_alone()
    {
        var store = await OpenAsync();
        var running = await store.AddRunAsync("text", "running", PbiSnapshot.Create("a"));
        var paused = await store.AddRunAsync("text", "paused", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(running.Id, RunState.Running);
        await store.SetRunStateAsync(paused.Id, RunState.Running);
        await store.AddTasksAsync(paused.Id, 1, [new TaskDraft("T", "d", ["c"], [])]);
        await store.SetTaskStateAsync(paused.Id, 1, TaskState.Running);
        var exec = await store.AddExecutionAsync(paused.Id, "implement", "implement", "sonnet");
        await store.FinishExecutionAsync(exec.Id, ExecutionState.Limited, 0, 0, "usage limit");
        var at = _time.GetUtcNow().AddHours(1);
        await store.PauseRunAsync(paused.Id, at);

        var n = await store.FailInterruptedRunsAsync("factory restarted");

        Assert.Equal(1, n);
        Assert.Equal(RunState.Failed, (await store.GetRunAsync(running.Id))!.State);
        var kept = (await store.GetRunAsync(paused.Id))!;
        Assert.Equal(RunState.Paused, kept.State);
        Assert.Null(kept.FailureReason);
        Assert.Equal(at, kept.ResumeAt);
        Assert.Equal(TaskState.Running, Assert.Single(await store.ListTasksAsync(paused.Id)).State);
        Assert.Equal(ExecutionState.Limited, Assert.Single(await store.ListExecutionsAsync(paused.Id)).State);
    }

    [Fact]
    public async Task SetRunState_rejects_illegal_transition()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetRunStateAsync(run.Id, RunState.Running));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.SetRunStateAsync(9999, RunState.Running));
    }

    [Fact]
    public async Task ListRuns_is_oldest_first()
    {
        var store = await OpenAsync();
        var a = await store.AddRunAsync("text", "a", PbiSnapshot.Create("a"));
        _time.Advance(TimeSpan.FromSeconds(1));
        var b = await store.AddRunAsync("text", "b", PbiSnapshot.Create("b"));
        _time.Advance(TimeSpan.FromSeconds(1));
        var c = await store.AddRunAsync("text", "c", PbiSnapshot.Create("c"));

        var list = await store.ListRunsAsync();
        Assert.Equal([a.Id, b.Id, c.Id], list.Select(r => r.Id));
    }

    [Fact]
    public async Task Execution_lifecycle()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        var exec = await store.AddExecutionAsync(run.Id, "plan", "planner", "opus");
        Assert.Equal(ExecutionState.Running, exec.State);
        Assert.Equal(run.Id, exec.RunId);
        Assert.Equal(_time.GetUtcNow(), exec.StartedAt);

        _time.Advance(TimeSpan.FromSeconds(30));
        var fin = await store.FinishExecutionAsync(exec.Id, ExecutionState.Succeeded, 10, 20, null);
        Assert.Equal(ExecutionState.Succeeded, fin.State);
        Assert.Equal(10, fin.InputTokens);
        Assert.Equal(20, fin.OutputTokens);
        Assert.Equal(_time.GetUtcNow(), fin.FinishedAt);
        Assert.Null(fin.Error);

        var list = await store.ListExecutionsAsync(run.Id);
        Assert.Equal(fin, Assert.Single(list));
    }

    [Fact]
    public async Task AppendOutput_assigns_increasing_seq_per_execution()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "t", PbiSnapshot.Create("a"));
        var e1 = await store.AddExecutionAsync(run.Id, "s", "r", "m");
        var e2 = await store.AddExecutionAsync(run.Id, "s2", "r", "m");

        var seqs = new List<int>();
        foreach (var t in new[] { "a", "b", "c" })
            seqs.Add((await store.AppendOutputAsync(e1.Id, "text", t)).Seq);
        Assert.Equal([1, 2, 3], seqs);
        Assert.Equal(1, (await store.AppendOutputAsync(e2.Id, "text", "x")).Seq);

        var listed = await store.ListOutputAsync(e1.Id);
        Assert.Equal(["a", "b", "c"], listed.Select(o => o.Text));
    }

    [Fact]
    public async Task FailInterruptedRuns_only_touches_running()
    {
        var store = await OpenAsync();
        var queued = await store.AddRunAsync("text", "q", PbiSnapshot.Create("q"));
        var running = await store.AddRunAsync("text", "r", PbiSnapshot.Create("r"));
        var done = await store.AddRunAsync("text", "d", PbiSnapshot.Create("d"));
        await store.SetRunStateAsync(running.Id, RunState.Running);
        await store.SetRunStateAsync(done.Id, RunState.Running);
        await store.SetRunStateAsync(done.Id, RunState.Succeeded);
        await store.AddExecutionAsync(running.Id, "s", "r", "m");
        var doneExec = await store.AddExecutionAsync(done.Id, "s", "r", "m");
        await store.FinishExecutionAsync(doneExec.Id, ExecutionState.Succeeded, 1, 2, null);

        var n = await store.FailInterruptedRunsAsync("restart");

        Assert.Equal(1, n);
        var r = (await store.GetRunAsync(running.Id))!;
        Assert.Equal(RunState.Failed, r.State);
        Assert.Equal("restart", r.FailureReason);
        Assert.NotNull(r.FinishedAt);
        Assert.Equal(ExecutionState.Failed, (await store.ListExecutionsAsync(running.Id)).Single().State);
        Assert.Equal(ExecutionState.Succeeded, (await store.ListExecutionsAsync(done.Id)).Single().State);
        Assert.Equal(RunState.Queued, (await store.GetRunAsync(queued.Id))!.State);
        Assert.Equal(RunState.Succeeded, (await store.GetRunAsync(done.Id))!.State);
    }

    [Fact]
    public async Task Data_survives_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("pbi:1", "keep", PbiSnapshot.Create("kept"));
        await store.DisposeAsync();
        SqliteConnection.ClearAllPools();

        var again = await OpenAsync();
        var loaded = await again.GetRunAsync(run.Id);
        Assert.Equal("keep", loaded!.Title);
        Assert.Equal("kept", loaded.Snapshot.Text);
    }

    [Fact]
    public async Task A_finding_keeps_its_criterion_and_repair_origin()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewAsync(run.Id, new Review(1, 10, false, "s", [],
        [
            new ReviewFinding(RuleSeverity.Must, null, "x.cs", 3, "p", "f", "AC2", "late"),
            new ReviewFinding(RuleSeverity.Should, null, null, null, "q", null),
        ]));

        var findings = (await store.ListReviewsAsync(run.Id)).Single().Findings;

        Assert.Equal("AC2", findings[0].Criterion);
        Assert.Null(findings[1].Criterion);
        Assert.Equal("late", findings[0].Origin);
        Assert.Null(findings[1].Origin);
    }

    [Fact]
    public async Task Criterion_evidence_survives_a_restart()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewAsync(run.Id, new Review(1, 10, true, "s", [], [],
            Criteria:
            [
                new CriterionResult("AC1", true, "done",
                    [new CriterionEvidence("t/A.cs", 5, "Test_a"), new CriterionEvidence("s/B.cs", null, "code")]),
                new CriterionResult("AC2", true, "plain"),
            ]));
        await store.DisposeAsync();
        SqliteConnection.ClearAllPools();

        var again = await OpenAsync();
        var got = (await again.ListReviewsAsync(run.Id)).Single().Criteria;

        Assert.Equal([new CriterionEvidence("t/A.cs", 5, "Test_a"), new CriterionEvidence("s/B.cs", null, "code")],
            got[0].Evidence);
        Assert.Empty(got[1].Evidence);
    }

    [Fact]
    public async Task Verify_results_are_replaced_and_survive_a_restart()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var other = await store.AddRunAsync("text", "U", PbiSnapshot.Create("b"));
        await store.ReplaceVerifyResultsAsync(run.Id, [new VerifyResult("old", false, 1, TimeSpan.FromSeconds(1))]);
        await store.ReplaceVerifyResultsAsync(other.Id, [new VerifyResult("keep", true, 0, TimeSpan.FromSeconds(1))]);
        await store.ReplaceVerifyResultsAsync(run.Id,
        [
            new VerifyResult("build", true, 0, TimeSpan.FromMilliseconds(65500)),
            new VerifyResult("test", false, null, TimeSpan.FromMinutes(30)),
        ]);
        await store.DisposeAsync();
        SqliteConnection.ClearAllPools();

        var again = await OpenAsync();

        Assert.Equal(
        [
            new VerifyResult("build", true, 0, TimeSpan.FromMilliseconds(65500)),
            new VerifyResult("test", false, null, TimeSpan.FromMinutes(30)),
        ], await again.ListVerifyResultsAsync(run.Id));
        Assert.Equal("keep", Assert.Single(await again.ListVerifyResultsAsync(other.Id)).Name);
        await again.ReplaceVerifyResultsAsync(run.Id, []);
        Assert.Empty(await again.ListVerifyResultsAsync(run.Id));
    }

    [Fact]
    public async Task A_review_keeps_its_criterion_results_and_a_task_review_has_none()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewAsync(run.Id, new Review(2, 10, false, "s", [], [],
            Criteria: [new CriterionResult("AC1", true, "done"), new CriterionResult("AC2", false, "missing")]));
        await store.AddReviewAsync(run.Id, new Review(1, 11, true, "t", [], [], Task: 1));

        var got = await store.ListReviewsAsync(run.Id);

        Assert.Null(got[0].Task);
        Assert.Equal([new CriterionResult("AC1", true, "done"), new CriterionResult("AC2", false, "missing")], got[0].Criteria);
        Assert.Empty(got[1].Criteria);
    }

    private static readonly TaskDraft DraftA = new("Add the model", "Add the records.", ["AC1", "AC2"], ["src/core", "src/model"]);
    private static readonly TaskDraft DraftB = new("Store it", "Add the tables.", [], ["src/storage"]);

    private static void AssertDraft(TaskDraft expected, PlanTask actual)
    {
        Assert.Equal(expected.Title, actual.Title);
        Assert.Equal(expected.Description, actual.Description);
        Assert.Equal(expected.Criteria, actual.Criteria);
        Assert.Equal(expected.Areas, actual.Areas);
    }

    [Fact]
    public async Task Tasks_round_trip_in_number_order()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;

        var added = await store.AddTasksAsync(run, 1, [DraftA, DraftB]);

        var got = await store.ListTasksAsync(run);
        Assert.Equal([1, 2], added.Select(t => t.Number));
        Assert.Equal([1, 2], got.Select(t => t.Number));
        Assert.All(got, t => Assert.Equal(1, t.Plan));
        Assert.All(got, t => Assert.Equal(TaskState.Pending, t.State));
        AssertDraft(DraftA, got[0]);
        AssertDraft(DraftB, got[1]);
        Assert.Null(got[0].CommitSha);
    }

    [Fact]
    public async Task Added_tasks_take_the_next_free_number()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        var other = (await store.AddRunAsync("text", "U", PbiSnapshot.Create("c"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, DraftB]);

        var third = Assert.Single(await store.AddTasksAsync(run, 2, [DraftA]));

        Assert.Equal(3, third.Number);
        Assert.Equal(2, third.Plan);
        Assert.Equal([1, 2, 3], (await store.ListTasksAsync(run)).Select(t => t.Number));
        Assert.Equal([1], (await store.AddTasksAsync(other, 1, [DraftB])).Select(t => t.Number));
    }

    [Fact]
    public async Task A_draft_with_BlockedOn_is_stored_as_a_Blocked_task_and_read_back()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;

        var added = await store.AddTasksAsync(run, 1,
        [
            DraftA,
            new TaskDraft("Use it", "Bump.", ["AC2"], ["src/b"], BlockedOn: "serverAPI", BlockedReason: "Not published yet."),
            new TaskDraft("No reason", "", [], [], BlockedOn: "serverAPI"),
        ]);

        Assert.Equal([TaskState.Pending, TaskState.Blocked, TaskState.Blocked], added.Select(t => t.State));
        var got = await store.ListTasksAsync(run);
        Assert.Equal([null, "serverAPI", "serverAPI"], got.Select(t => t.BlockedOn));
        Assert.Equal([null, "Not published yet.", null], got.Select(t => t.BlockedReason));
        Assert.Equal(TaskState.Blocked, got[1].State);
    }

    [Fact]
    public async Task ReplacePendingTasksAsync_also_replaces_Blocked_tasks()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, DraftB, new TaskDraft("Wait", "", [], [], BlockedOn: "serverAPI")]);
        await store.SetTaskStateAsync(run, 1, TaskState.Done);

        var added = await store.ReplacePendingTasksAsync(run, 2, [new TaskDraft("Wait", "", [], [], BlockedOn: "serverAPI")]);

        Assert.Equal(TaskState.Blocked, Assert.Single(added).State);
        Assert.Equal([TaskState.Done, TaskState.Replaced, TaskState.Replaced, TaskState.Blocked],
            (await store.ListTasksAsync(run)).Select(t => t.State));
    }

    [Fact]
    public async Task UnblockTasksAsync_makes_Blocked_tasks_Pending_adds_the_note_and_stores_the_unblock()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, new TaskDraft("Wait", "Use it.", [], [], BlockedOn: "serverAPI", BlockedReason: "r")]);
        await store.SetTaskDoneAsync(run, 1, "abc", []);

        await store.SetRunStateAsync(run, RunState.Running);
        await store.SetRunStateAsync(run, RunState.Blocked);
        var queued = await store.UnblockTasksAsync(run, "Version 1.2 is out");
        Assert.Equal(RunState.Queued, queued.State);
        await store.SetRunStateAsync(run, RunState.Running);
        await store.SetRunStateAsync(run, RunState.Blocked);
        await store.UnblockTasksAsync(run, "  ");

        var tasks = await store.ListTasksAsync(run);
        Assert.Equal([TaskState.Done, TaskState.Pending], tasks.Select(t => t.State));
        Assert.Equal(DraftA.Description, tasks[0].Description);
        Assert.Equal("Use it.\n\nDeveloper's note on unblock: Version 1.2 is out", tasks[1].Description);
        var unblocks = await store.ListUnblocksAsync(run);
        Assert.Equal(["Version 1.2 is out", null], unblocks.Select(u => u.Note));
        Assert.All(unblocks, u => Assert.NotEqual(default, u.At));
    }

    [Fact]
    public async Task UnblockTasksAsync_of_a_run_that_is_not_Blocked_changes_nothing()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [new TaskDraft("Wait", "Use it.", [], [], BlockedOn: "serverAPI")]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.UnblockTasksAsync(run, "n"));

        Assert.Equal(TaskState.Blocked, Assert.Single(await store.ListTasksAsync(run)).State);
        Assert.Empty(await store.ListUnblocksAsync(run));
    }

    [Fact]
    public async Task UnblockTasksAsync_of_an_unknown_run_throws()
    {
        var store = await OpenAsync();
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.UnblockTasksAsync(99, null));
    }

    [Fact]
    public async Task FailInterruptedRunsAsync_leaves_Blocked_tasks_alone()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, new TaskDraft("Wait", "", [], [], BlockedOn: "serverAPI")]);
        await store.SetRunStateAsync(run, RunState.Running);
        await store.SetTaskStateAsync(run, 1, TaskState.Running);

        await store.FailInterruptedRunsAsync("restart");

        Assert.Equal([TaskState.Stopped, TaskState.Blocked], (await store.ListTasksAsync(run)).Select(t => t.State));
    }

    [Fact]
    public async Task ReplacePendingTasksAsync_replaces_only_pending_tasks()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, DraftB, DraftA, DraftB]);
        await store.SetTaskStateAsync(run, 1, TaskState.Done);
        await store.SetTaskStateAsync(run, 2, TaskState.Failed);

        var added = await store.ReplacePendingTasksAsync(run, 2, [DraftB, DraftA]);

        Assert.Equal([5, 6], added.Select(t => t.Number));
        var got = await store.ListTasksAsync(run);
        Assert.Equal(
            [TaskState.Done, TaskState.Failed, TaskState.Replaced, TaskState.Replaced, TaskState.Pending, TaskState.Pending],
            got.Select(t => t.State));
        Assert.Equal([1, 1, 1, 1, 2, 2], got.Select(t => t.Plan));
        AssertDraft(DraftB, got[4]);
        AssertDraft(DraftA, got[5]);
    }

    [Fact]
    public async Task ReplaceTasksAsync_replaces_given_and_pending_tasks_and_adds_copies()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, DraftB, DraftA]);
        await store.SetTaskStateAsync(run, 1, TaskState.Done);
        await store.SetTaskStateAsync(run, 2, TaskState.Failed);
        var done = (await store.ListTasksAsync(run))[0];

        var added = await store.ReplaceTasksAsync(run, 3, [2], [DraftB with { FixRound = 2 }, DraftA]);

        Assert.Equal([4, 5], added.Select(t => t.Number));
        var got = await store.ListTasksAsync(run);
        Assert.Equal(
            [TaskState.Done, TaskState.Replaced, TaskState.Replaced, TaskState.Pending, TaskState.Pending],
            got.Select(t => t.State));
        Assert.Equal(done with { Criteria = [], Areas = [] }, got[0] with { Criteria = [], Areas = [] });
        Assert.Equal(done.Criteria, got[0].Criteria);
        Assert.Equal(done.Areas, got[0].Areas);
        Assert.Equal([3, 3], got.Skip(3).Select(t => t.Plan));
        Assert.Equal(2, got[3].FixRound);
        Assert.Null(got[4].FixRound);
        AssertDraft(DraftB, got[3]);
        AssertDraft(DraftA, got[4]);
    }

    [Fact]
    public async Task ReplaceTasksAsync_for_an_unknown_run_fails_and_changes_nothing()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA]);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.ReplaceTasksAsync(run + 100, 2, [1], [DraftB]));

        var got = Assert.Single(await store.ListTasksAsync(run));
        Assert.Equal(TaskState.Pending, got.State);
    }

    [Fact]
    public async Task SetTaskDoneAsync_stores_the_commit_and_the_files()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA]);
        await store.SetTaskStateAsync(run, 1, TaskState.Running);

        var done = await store.SetTaskDoneAsync(run, 1, "abc123", ["b.cs", "a.cs", "dir/ö c.cs"]);

        var got = Assert.Single(await store.ListTasksAsync(run));
        foreach (var task in new[] { done, got })
        {
            Assert.Equal(TaskState.Done, task.State);
            Assert.Equal("abc123", task.CommitSha);
            Assert.Equal(["b.cs", "a.cs", "dir/ö c.cs"], task.ChangedFiles!);
        }
    }

    [Fact]
    public async Task SetTaskDoneAsync_stores_the_lines_and_reads_unknown_as_null()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        await store.AddTasksAsync(run, 1, [DraftA, DraftA]);

        await store.SetTaskDoneAsync(run, 1, "abc", ["a.cs"], 12, 0);
        await store.SetTaskDoneAsync(run, 2, "def", ["b.cs"]);

        var tasks = await store.ListTasksAsync(run);
        Assert.Equal(12, tasks[0].LinesAdded);
        Assert.Equal(0, tasks[0].LinesRemoved);
        Assert.Null(tasks[1].LinesAdded);
        Assert.Null(tasks[1].LinesRemoved);
    }

    [Fact]
    public async Task Replans_round_trip_oldest_first()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;
        var first = new Replan(2, 3, 41, false, "cannot be done", ["AC1", "AC3"]);
        var second = new Replan(3, 5, 57, true, "split it again", []);

        var firstAt = _time.GetUtcNow();
        await store.AddReplanAsync(run, first);
        _time.Advance(TimeSpan.FromMinutes(1));
        await store.AddReplanAsync(run, second);

        var got = await store.ListReplansAsync(run);
        Assert.Equal(2, got.Count);
        AssertSame(first, got[0]);
        AssertSame(second, got[1]);
        Assert.Equal(firstAt, got[0].At);
        Assert.Equal(_time.GetUtcNow(), got[1].At);
    }

    private static void AssertSame(Replan expected, Replan actual)
    {
        Assert.Equal(expected.Plan, actual.Plan);
        Assert.Equal(expected.FailedTask, actual.FailedTask);
        Assert.Equal(expected.ExecutionId, actual.ExecutionId);
        Assert.Equal(expected.Solvable, actual.Solvable);
        Assert.Equal(expected.Reason, actual.Reason);
        Assert.Equal(expected.Met, actual.Met);
    }

    [Fact]
    public async Task Executions_feedback_and_reviews_carry_their_task()
    {
        var store = await OpenAsync();
        var run = (await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"))).Id;

        var plain = await store.AddExecutionAsync(run, "investigate", "investigate", "sonnet");
        var tasked = await store.AddExecutionAsync(run, "implement", "implement", "sonnet", 1, task: 2);
        await store.AddFeedbackAsync(run, "implement", AttemptFeedback.Create(1, "agent", "r1", "s", "d", []), task: 1);
        await store.AddFeedbackAsync(run, "implement", AttemptFeedback.Create(1, "agent", "r2", "s", "d", []), task: 2);
        await store.AddFeedbackAsync(run, "review", AttemptFeedback.Create(1, "review", "r3", "s", "d", []), task: 2);
        await store.AddFeedbackAsync(run, "implement", AttemptFeedback.Create(1, "agent", "r4", "s", "d", []));
        await store.AddReviewAsync(run, new Review(1, tasked.Id, true, "ok", [], [], Task: 2));
        await store.AddReviewAsync(run, new Review(1, plain.Id, true, "plain", [], []));

        Assert.Null(plain.Task);
        Assert.Equal(2, tasked.Task);
        Assert.Equal([null, 2], (await store.ListExecutionsAsync(run)).Select(e => e.Task));
        Assert.Equal(["r2"], (await store.ListFeedbackAsync(run, "implement", task: 2)).Select(f => f.Feedback.Reason));
        Assert.Equal(["r2", "r3"], (await store.ListFeedbackAsync(run, task: 2)).Select(f => f.Feedback.Reason));
        Assert.Equal(["r1", "r2", "r3", "r4"], (await store.ListFeedbackAsync(run)).Select(f => f.Feedback.Reason));
        var stored = await store.ListStoredFeedbackAsync(run);
        Assert.Equal([1, 2, 2, null], stored.Select(f => f.Task));
        Assert.Equal(["implement", "implement", "review", "implement"], stored.Select(f => f.Step));
        Assert.Equal(["r1", "r2", "r3", "r4"], stored.Select(f => f.Feedback.Reason));
        Assert.Equal([2, null], (await store.ListReviewsAsync(run)).Select(r => r.Task));
    }

    [Fact]
    public async Task Interrupted_runs_leave_their_running_tasks_Stopped()
    {
        var store = await OpenAsync();
        var running = (await store.AddRunAsync("text", "r", PbiSnapshot.Create("r"))).Id;
        var waiting = (await store.AddRunAsync("text", "q", PbiSnapshot.Create("q"))).Id;
        await store.SetRunStateAsync(running, RunState.Running);
        await store.AddTasksAsync(running, 1, [DraftA, DraftB, DraftA]);
        await store.SetTaskDoneAsync(running, 1, "abc", ["a.cs"]);
        await store.SetTaskStateAsync(running, 2, TaskState.Running);
        await store.AddTasksAsync(waiting, 1, [DraftA]);
        await store.SetTaskStateAsync(waiting, 1, TaskState.Running);

        await store.FailInterruptedRunsAsync("restart");

        Assert.Equal([TaskState.Done, TaskState.Stopped, TaskState.Pending],
            (await store.ListTasksAsync(running)).Select(t => t.State));
        Assert.Equal(TaskState.Running, Assert.Single(await store.ListTasksAsync(waiting)).State);
    }

    [Fact]
    public async Task A_review_stored_before_this_increment_reads_with_no_criterion()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewAsync(run.Id, new Review(1, 10, false, "s", [], []));
        SqliteConnection.ClearAllPools();
        await using (var conn = new SqliteConnection($"Data Source={DbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE reviews SET findings = $f";
            cmd.Parameters.AddWithValue("$f",
                "[{\"severity\":\"must\",\"rule\":\"a\",\"file\":\"x.cs\",\"line\":3,\"problem\":\"p\",\"fix\":\"f\"}]");
            await cmd.ExecuteNonQueryAsync();
        }

        var finding = Assert.Single((await store.ListReviewsAsync(run.Id)).Single().Findings);

        Assert.Equal("p", finding.Problem);
        Assert.Null(finding.Criterion);
    }
}
