using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Storage.Tests;

public sealed class ReviewPanelStorageTests : IDisposable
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
    public async Task Review_round_trip_keeps_reviewer_round_model_status_and_id()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var first = await store.AddReviewAsync(run.Id, new Review(1, 10, false, "bad", [], [])
            { Reviewer = "code-quality", Round = 1, Model = "m1", Status = ReviewStatus.Fail });
        var second = await store.AddReviewAsync(run.Id, new Review(1, 11, true, "ok", [], [])
            { Reviewer = "acceptance", Round = 2, Model = "m2", Status = ReviewStatus.Pass });

        Assert.True(second > first);
        var got = await store.ListReviewsAsync(run.Id);
        Assert.Equal(2, got.Count);
        Assert.Equal(first, got[0].Id);
        Assert.Equal("code-quality", got[0].Reviewer);
        Assert.Equal(1, got[0].Round);
        Assert.Equal("m1", got[0].Model);
        Assert.Equal(ReviewStatus.Fail, got[0].Status);
        Assert.Equal(second, got[1].Id);
        Assert.Equal(ReviewStatus.Pass, got[1].Status);
        Assert.Equal(2, got[1].Round);
    }

    [Fact]
    public async Task Old_review_rows_read_back_with_null_reviewer_and_round()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewAsync(run.Id, new Review(1, 10, true, "ok", [], [], Task: 1));

        var got = Assert.Single(await store.ListReviewsAsync(run.Id));
        Assert.Null(got.Reviewer);
        Assert.Null(got.Round);
        Assert.Null(got.Model);
        Assert.Null(got.Status);
    }

    [Fact]
    public async Task Finding_history_round_trips_and_legacy_json_remains_readable()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        ReviewFinding[] findings =
        [
            new(RuleSeverity.Must, "r1", "a.cs", 2, "first", "fix", "c1") { History = "new" },
            new(RuleSeverity.Should, null, "b.cs", 4, "second", null, "c2") { History = "repeat" },
            new(RuleSeverity.Must, null, null, null, "third", null),
        ];
        var id = await store.AddReviewAsync(run.Id, new Review(2, 10, false, "review", [], findings));

        Assert.Equal(findings, Assert.Single(await store.ListReviewsAsync(run.Id)).Findings);

        await using var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT findings FROM reviews WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        var json = (string)(await cmd.ExecuteScalarAsync())!;
        using (var document = System.Text.Json.JsonDocument.Parse(json))
        {
            var rows = document.RootElement;
            Assert.Equal("new", rows[0].GetProperty("history").GetString());
            Assert.Equal("repeat", rows[1].GetProperty("history").GetString());
            Assert.False(rows[2].TryGetProperty("history", out _));
        }

        cmd.CommandText = "UPDATE reviews SET findings = $json WHERE id = $id";
        cmd.Parameters.AddWithValue("$json", """
            [{"severity":"must","rule":"old-rule","file":"old.cs","line":8,"problem":"old problem","fix":"old fix","criterion":"old-ac"}]
            """);
        await cmd.ExecuteNonQueryAsync();
        var legacy = Assert.Single(Assert.Single(await store.ListReviewsAsync(run.Id)).Findings);
        Assert.Equal(new ReviewFinding(RuleSeverity.Must, "old-rule", "old.cs", 8, "old problem", "old fix", "old-ac"), legacy);
        Assert.Null(legacy.History);
    }

    [Fact]
    public async Task Criterion_metadata_and_legacy_verdict_survive_reopen()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        ReviewFinding[] findings =
        [
            new(RuleSeverity.Must, null, null, null, "defect", null, "AC1") { Grounding = "criterion", CriterionEvidence = new("defect", "twice", "wrong") },
            new(RuleSeverity.Must, null, null, null, "gap", null, "AC1") { Grounding = "criterion", CriterionEvidence = new("test-gap", "twice", "unverified", new("gap-found", ["Orders.Cancel"], null, "fee")) },
            new(RuleSeverity.Must, null, null, null, "absent", null, "AC1") { Grounding = "criterion", CriterionEvidence = new("test-gap", "twice", "unverified", new("no-tests-found", null, "tests/orders", "fee")) },
            new(RuleSeverity.Should, null, null, null, "omitted", null, "AC1") { CriterionDemotionReason = "Missing evidence" },
        ];
        await store.AddReviewAsync(run.Id, new Review(1, 10, false, "new", [], findings));
        var legacyId = await store.AddReviewAsync(run.Id, new Review(2, 11, false, "old", [], []));
        const string legacy = """[{"severity":"must","rule":"old-rule","file":"old.cs","line":8,"problem":"old problem","fix":"old fix","criterion":"old-ac"},{"severity":"should","problem":"advice"}]""";
        await using var conn = new SqliteConnection($"Data Source={DbPath}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE reviews SET findings = $json WHERE id = $id";
        cmd.Parameters.AddWithValue("$json", legacy);
        cmd.Parameters.AddWithValue("$id", legacyId);
        await cmd.ExecuteNonQueryAsync();
        await store.DisposeAsync();
        _stores.Remove(store);
        var reopened = await OpenAsync();
        var strict = await reopened.ListReviewsAsync(run.Id);
        var display = await ((IRunDetailReviewReader)reopened).ListRunDetailReviewsAsync(run.Id);
        foreach (var reviews in new[] { strict, display.Select(d => d.Review).ToArray() })
        {
            Assert.False(reviews[0].Approved);
            var rows = reviews[0].Findings;
            Assert.Equal(new[] { RuleSeverity.Must, RuleSeverity.Must, RuleSeverity.Must, RuleSeverity.Should }, rows.Select(f => f.Severity));
            Assert.Equal("wrong", rows[0].CriterionEvidence!.Failure);
            Assert.Equal("Orders.Cancel", Assert.Single(rows[1].CriterionEvidence!.Inspection!.InspectedTests!));
            Assert.Equal("fee", rows[1].CriterionEvidence!.Inspection!.Missing);
            Assert.Equal("tests/orders", rows[2].CriterionEvidence!.Inspection!.Searched);
            Assert.Equal("fee", rows[2].CriterionEvidence!.Inspection!.Missing);
            Assert.Equal("Missing evidence", rows[3].CriterionDemotionReason);
            Assert.False(reviews[1].Approved);
            Assert.Equal(new[] { "old problem", "advice" }, reviews[1].Findings.Select(f => f.Problem));
            Assert.Equal("old-rule", reviews[1].Findings[0].Rule);
            Assert.Equal(RuleSeverity.Should, reviews[1].Findings[1].Severity);
        }
        cmd.CommandText = "SELECT findings FROM reviews WHERE id = $id";
        Assert.Equal(legacy, (string)(await cmd.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Decisions_round_trip_oldest_first()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack, ["5:finding:0"], ["6:finding:1"], "fix it"));
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(2, ReviewAction.Accept, [], ["7:finding:0"], null));

        var got = await store.ListReviewDecisionsAsync(run.Id);
        Assert.Equal(2, got.Count);
        Assert.Equal(1, got[0].Round);
        Assert.Equal(ReviewAction.SendBack, got[0].Action);
        Assert.Equal(["5:finding:0"], got[0].Selected);
        Assert.Equal(["6:finding:1"], got[0].Dismissed);
        Assert.Equal("fix it", got[0].Note);
        Assert.Equal(_time.GetUtcNow(), got[0].At);
        Assert.Equal(ReviewAction.Accept, got[1].Action);
        Assert.Null(got[1].Note);
        Assert.Empty(await store.ListReviewDecisionsAsync(999));
    }

    [Fact]
    public async Task Fix_round_and_explanation_round_trip_on_tasks()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        var tasks = await store.AddTasksAsync(run.Id, 1,
        [
            new TaskDraft("One", "d", ["c1"], []),
            new TaskDraft("Fix review findings (round 1)", "d", [], [], FixRound: 1),
        ]);
        Assert.Null(tasks[0].FixRound);
        Assert.Equal(1, tasks[1].FixRound);
        Assert.Null(tasks[1].Explanation);

        var updated = await store.SetTaskExplanationAsync(run.Id, tasks[1].Number, "nothing to change");
        Assert.Equal("nothing to change", updated.Explanation);

        var listed = await store.ListTasksAsync(run.Id);
        Assert.Equal(1, listed[1].FixRound);
        Assert.Equal("nothing to change", listed[1].Explanation);
        Assert.Null(listed[0].Explanation);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.SetTaskExplanationAsync(run.Id, 99, "x"));
    }

    [Fact]
    public async Task ReviewFailed_does_not_set_finished_at_but_accept_does()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        var failed = await store.SetRunStateAsync(run.Id, RunState.ReviewFailed, "review panel round 1: acceptance failed");
        Assert.Equal(RunState.ReviewFailed, failed.State);
        Assert.Null(failed.FinishedAt);

        var accepted = await store.SetRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(_time.GetUtcNow(), accepted.FinishedAt);
    }

    [Fact]
    public async Task FailInterruptedRunsAsync_leaves_Blocked_runs_and_their_tasks_alone()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.AddTasksAsync(run.Id, 1,
            [new TaskDraft("Use API", "D", [], [], BlockedOn: "serverAPI", BlockedReason: "later")]);
        var blocked = await store.SetRunStateAsync(run.Id, RunState.Blocked);
        Assert.Null(blocked.FailureReason);
        Assert.Null(blocked.FinishedAt);

        var count = await store.FailInterruptedRunsAsync("restart");

        Assert.Equal(0, count);
        Assert.Equal(RunState.Blocked, (await store.GetRunAsync(run.Id))!.State);
        Assert.Equal(TaskState.Blocked, Assert.Single(await store.ListTasksAsync(run.Id)).State);
    }

    [Fact]
    public async Task FailInterruptedRunsAsync_leaves_ReviewFailed_runs_alone()
    {
        var store = await OpenAsync();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(run.Id, RunState.Running);
        await store.SetRunStateAsync(run.Id, RunState.ReviewFailed, "reason");

        var count = await store.FailInterruptedRunsAsync("restart");

        Assert.Equal(0, count);
        var read = (await store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.ReviewFailed, read.State);
        Assert.Equal("reason", read.FailureReason);
        Assert.Null(read.FinishedAt);
    }

    [Fact]
    public async Task Migration_from_v8_keeps_existing_reviews()
    {
        var first = await OpenAsync();
        var run = await first.AddRunAsync("text", "Eight", PbiSnapshot.Create("t"));
        await first.AddReviewAsync(run.Id, new Review(1, 10, false, "needs work", ["a"],
            [new ReviewFinding(RuleSeverity.Must, "a", "x.cs", 3, "p", "f")]));
        SqliteConnection.ClearAllPools();
        await using (var conn = new SqliteConnection($"Data Source={DbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = SchemaUpgradeTests.DropV9 + "PRAGMA user_version = 8;";
            await cmd.ExecuteNonQueryAsync();
        }

        var store = await OpenAsync();

        var review = Assert.Single(await store.ListReviewsAsync(run.Id));
        Assert.Equal("needs work", review.Summary);
        Assert.Single(review.Findings);
        Assert.Null(review.Reviewer);
        Assert.Null(review.Round);
        Assert.Null(review.Status);
        Assert.Empty(await store.ListReviewDecisionsAsync(run.Id));
    }
}
