using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class RuleSnapshotRunTests
{
    private static readonly AgentResult Ok = new(true, null, 1, 1);
    private static readonly AgentResult Broken = new(false, "fixture failure after capture", 1, 1);
    private static readonly Rule Policy = new("policy", RuleKind.Coding, RuleSeverity.Must, ["r"], ["docs/**"], "Policy v1");
    private const string Pass = """{"summary":"fine","findings":[]}""";
    private const string Acceptance = """{"summary":"fine","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}""";

    [Fact]
    public async Task Reopened_retry_dispatches_v1_and_selects_review_rules_for_the_new_changed_files()
    {
        await using var h = new Harness(enabled: false);
        var deletedCoding = Policy with { Id = "deleted-coding", Text = "Deleted coding guidance" };
        var deletedReview = new Rule("deleted-review", RuleKind.Review, RuleSeverity.Should, ["r"], ["src/**"], "Deleted review guidance");
        var foreign = deletedReview with { Id = "foreign", Repos = ["elsewhere"], Text = "Foreign repository guidance" };
        var expected = RuleSnapshot.Capture(new RuleSet([Policy, deletedCoding, deletedReview, foreign], []));
        foreach (var rule in expected.Definitions.Rules) await WriteAsync(h, rule);

        await h.Store.InitializeAsync();
        var a = await h.Scheduler.SubmitAsync("text", "A", "First PBI", "r");
        h.Workspaces.ChangedFiles = [["docs/guide.md"]];
        (long Version, string Revision, string Payload, string Source, string CapturedAt)? atFirstDispatch = null;
        var answer = h.Runner.Handler!;
        h.PanelResponse = (name, _) => name == "acceptance" ? Acceptance : Pass;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (index == 0)
            {
                // Bypass the run store and read the row while the first agent request is being delivered.
                await using var conn = Connection(h);
                await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT format_version, revision, payload, source, captured_at FROM rule_snapshots WHERE run_id = $id";
                cmd.Parameters.AddWithValue("$id", a.Id);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                if (await reader.ReadAsync(ct))
                    atFirstDispatch = (reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4));
            }
            return call.Request.Role == "review" ? Broken : await answer(call, index, ct);
        };
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Failed);
        var captured = Assert.IsType<(long Version, string Revision, string Payload, string Source, string CapturedAt)>(atFirstDispatch);
        // Canonical payload compares all six fields, including the rule excluded for this repository.
        Assert.Equal((long)RuleSnapshot.FormatVersion, captured.Version);
        Assert.Equal(expected.Payload, captured.Payload);
        Assert.Equal(expected.Revision, captured.Revision);
        Assert.Equal("configured-folder", captured.Source);
        Assert.True(DateTimeOffset.TryParse(captured.CapturedAt, out _));
        var firstRequests = h.Runner.Requests;
        AssertRules(Assert.Single(firstRequests, r => r.Role == "implement"), deletedCoding, Policy);
        AssertRules(Assert.Single(firstRequests, r => r.Role == "review"), deletedCoding, Policy);

        var edited = Policy with { Text = "Policy v2" };
        await WriteAsync(h, edited);
        var folder = Path.Combine(Path.GetDirectoryName(h.DatabasePath)!, "rules");
        File.Delete(Path.Combine(folder, deletedCoding.Id + ".md"));
        File.Delete(Path.Combine(folder, deletedReview.Id + ".md"));
        h.Runner.Handler = answer;
        var b = await h.Scheduler.SubmitAsync("text", "B", "Second PBI", "r");
        await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Succeeded);
        var bRequest = Assert.Single(h.Runner.Requests.Skip(firstRequests.Count), r => r.Role == "implement");
        Assert.Equal(WorktreeOf(await h.Store.GetRunAsync(b.Id)), bRequest.WorkingDirectory);
        AssertRules(bRequest, edited);

        var beforeRetry = h.Runner.Requests.Count;
        var aWorktree = WorktreeOf(await h.Store.GetRunAsync(a.Id));
        Directory.CreateDirectory(aWorktree); // Fake workspace provider does not materialize the worktree.
        await h.ReopenAsync();
        h.Workspaces.ChangedFiles = [["src/feature.cs"]];
        h.Runner.Handler = (call, index, ct) => call.Request.Role == "review" && !IsPanel(call.Request)
            ? Task.FromResult(new AgentResult(true, null, 1, 1, """
                {"summary":"advice","findings":[{"severity":"must","rule":"deleted-review","file":"src/feature.cs","line":1,"problem":"Follow the guidance"}]}
                """)) : answer(call, index, ct);
        await h.StartLoopAsync();
        Assert.NotNull(await h.Scheduler.RetryAsync(a.Id, null));
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Succeeded);

        var retried = h.Runner.Requests.Skip(beforeRetry).ToArray();
        var implement = Assert.Single(retried, r => r.Role == "implement");
        Assert.Equal(aWorktree, implement.WorkingDirectory);
        AssertRules(implement, deletedCoding, Policy);
        var ordinary = Assert.Single(retried, r => r.Role == "review" && !IsPanel(r));
        AssertRules(ordinary, deletedReview);
        var panel = retried.Where(IsPanel).ToArray();
        Assert.NotEmpty(panel);
        Assert.All(panel, r => AssertRules(r, deletedReview));
        var review = Assert.Single(await h.Store.ListReviewsAsync(a.Id), r => r.Task is not null);
        var advice = Assert.Single(review.Findings);
        Assert.Equal("deleted-review", advice.Rule);
        Assert.Equal(RuleSeverity.Should, advice.Severity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Same_process_resume_keeps_the_captured_policy_even_when_empty(bool empty)
    {
        await using var h = new Harness(review: false, investigate: false);
        if (!empty) await WriteAsync(h, Policy);
        h.Runner.Script(new AgentResult(false, "usage limit reached", 0, 0, UsageLimited: true), Ok);
        var run = await h.ExecuteAsync(RunState.Paused);
        var captured = await h.Store.GetRuleSnapshotAsync(run.Id);
        Assert.NotNull(captured);
        Rule[] expected = empty ? [] : [Policy];
        Assert.Equal(RuleSnapshot.Capture(new RuleSet(expected, [])).Revision, captured.Revision);
        AssertRules(Assert.Single(h.Runner.Requests), expected);

        await WriteAsync(h, Policy with { Text = "Policy v2" });
        Assert.NotNull(await h.Scheduler.ResumeAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        AssertRules(Assert.Single(h.Runner.Requests.Skip(1)), expected);
    }

    [Fact]
    public async Task Failed_validation_has_no_snapshot_but_corrected_retry_captures_once()
    {
        await using var h = new Harness(review: false, investigate: false);
        await WriteAsync(h, Policy);
        await h.WriteRuleAsync("invalid", "No front matter");
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Contains("no front matter", run.FailureReason);
        Assert.Null(await h.Store.GetRuleSnapshotAsync(run.Id));
        Assert.Empty(h.Runner.Requests);
        Assert.DoesNotContain("create", h.Workspaces.Calls);

        var corrected = Policy with { Id = "invalid", Text = "Corrected rule" };
        await WriteAsync(h, corrected);
        h.Runner.Script(Broken, Ok);
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.Failed, 2);
        AssertRules(Assert.Single(h.Runner.Requests), corrected, Policy);
        Assert.NotNull(await h.Store.GetRuleSnapshotAsync(run.Id));

        await WriteAsync(h, corrected with { Text = "Changed after capture" });
        Directory.CreateDirectory(WorktreeOf(await h.Store.GetRunAsync(run.Id)));
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        AssertRules(Assert.Single(h.Runner.Requests.Skip(1)), corrected, Policy);
    }

    [Fact]
    public async Task A_write_that_fails_after_insert_rolls_back_before_dispatch()
    {
        await using var h = new Harness(review: false, investigate: false);
        await WriteAsync(h, Policy);
        await h.Store.InitializeAsync();
        // RAISE(FAIL) does not roll back earlier changes in the statement on its own.
        await ExecuteSqlAsync(h, """
            CREATE TRIGGER reject_snapshot AFTER INSERT ON rule_snapshots
            BEGIN SELECT RAISE(FAIL, 'fixture snapshot write failure'); END;
            """);
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Contains("fixture snapshot write failure", run.FailureReason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("load-rules", execution.Stage);
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Empty(h.Runner.Requests);
        Assert.DoesNotContain("create", h.Workspaces.Calls);

        await h.ReopenAsync();
        Assert.Null(await h.Store.GetRuleSnapshotAsync(run.Id));
        await ExecuteSqlAsync(h, "DROP TRIGGER reject_snapshot");
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        AssertRules(Assert.Single(h.Runner.Requests), Policy);
    }

    [Fact]
    public async Task Competing_writers_return_the_same_committed_winner()
    {
        await using var h = new Harness();
        await h.Store.InitializeAsync();
        var run = await h.Scheduler.SubmitAsync("text", "Run", "PBI", "r");
        await using var other = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        var v1 = RuleSnapshot.Capture(new RuleSet([Policy], []));
        var v2 = RuleSnapshot.Capture(new RuleSet([Policy with { Text = "Policy v2" }], []));
        var returned = await Task.WhenAll(
            Task.Run(() => h.Store.CaptureRuleSnapshotAsync(run.Id, v1)),
            Task.Run(() => other.CaptureRuleSnapshotAsync(run.Id, v2)));
        var winner = await other.GetRuleSnapshotAsync(run.Id);
        Assert.NotNull(winner);
        Assert.Contains(winner.Revision, new[] { v1.Revision, v2.Revision });
        Assert.All(returned, capture => Assert.Equal(winner.Payload, capture.Payload));
    }

    [Fact]
    public async Task Unreadable_committed_snapshot_does_not_fall_back_to_disk()
    {
        await using var h = new Harness(review: false, investigate: false);
        await WriteAsync(h, Policy);
        await h.Store.InitializeAsync();
        var run = await h.Scheduler.SubmitAsync("text", "Run", "PBI", "r");
        await h.Store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(new RuleSet([Policy], [])));
        await ExecuteSqlAsync(h, "UPDATE rule_snapshots SET revision = 'invalid'");
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Empty(h.Runner.Requests);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("load-rules", execution.Stage);
        Assert.Equal(ExecutionState.Failed, execution.State);
        await Assert.ThrowsAsync<InvalidDataException>(() => h.Store.GetRuleSnapshotAsync(run.Id));
    }

    [Fact]
    public async Task Original_v1_row_restores_legacy_selection_and_rejects_mismatched_version()
    {
        const string payload = """{"version":1,"rules":[{"id":"sub/accent","kind":"review","severity":"should","repos":["Zulu","alpha"],"paths":["tests/**","src/**"],"text":"Use \u0022caf\u00E9\u0022.\u000AKeep \u005C and \uD83D\uDCCC."}]}""";
        const string revision = "0842F814E465ADE83FB2A419B7405416B5F95EBA8717F1AAB7108D50758BF32F";
        await using var h = new Harness(review: false, investigate: false);
        await h.Store.InitializeAsync();
        var run = await h.Scheduler.SubmitAsync("text", "Run", "PBI", "r");
        await h.Store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(RuleSet.Empty));
        await using (var conn = Connection(h))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE rule_snapshots SET format_version=1, revision=$revision, payload=$payload WHERE run_id=$id";
            cmd.Parameters.AddWithValue("$revision", revision);
            cmd.Parameters.AddWithValue("$payload", payload);
            cmd.Parameters.AddWithValue("$id", run.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        var snapshot = (await h.Store.GetRuleSnapshotAsync(run.Id))!;
        Assert.Equal(payload, snapshot.Payload);
        Assert.Equal(revision, snapshot.Revision);
        Assert.Single(snapshot.Definitions.ForReview("alpha", ["src/a"]));
        Assert.Empty(snapshot.Definitions.ForImplement("alpha"));
        Assert.Empty(snapshot.Definitions.ForInvestigate("alpha", ["src/a"]));
        Assert.Empty(snapshot.Definitions.ForReplan("alpha", ["src/a"]));
        await ExecuteSqlAsync(h, "UPDATE rule_snapshots SET format_version=2");
        await Assert.ThrowsAsync<InvalidDataException>(() => h.Store.GetRuleSnapshotAsync(run.Id));
    }

    private static string WorktreeOf(Run? run) => Assert.IsType<string>(run?.WorktreePath);

    private static bool IsPanel(AgentRequest r) => r.Role == "review" && r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);

    private static void AssertRules(AgentRequest request, params Rule[] expected)
    {
        const string open = "<rules>", close = "</rules>";
        if (expected.Length == 0)
        {
            Assert.DoesNotContain(open, request.Prompt);
            return;
        }
        var start = request.Prompt.IndexOf(open, StringComparison.Ordinal);
        var end = request.Prompt.IndexOf(close, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, $"Missing rule block in {request.Role} request");
        Assert.Equal(RulePrompt.Block(expected), request.Prompt[start..(end + close.Length)]);
    }

    private static Task WriteAsync(Harness h, Rule rule) => h.WriteRuleAsync(rule.Id, $"""
        ---
        kind: {rule.Kind.ToString().ToLowerInvariant()}
        severity: {rule.Severity.ToString().ToLowerInvariant()}
        repos: [{string.Join(", ", rule.Repos)}]
        paths: [{string.Join(", ", rule.Paths)}]
        ---
        {rule.Text}
        """);

    private static SqliteConnection Connection(Harness h) =>
        new(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath, Pooling = false }.ToString());

    private static async Task ExecuteSqlAsync(Harness h, string sql)
    {
        await using var conn = Connection(h);
        await conn.OpenAsync();
        await using var command = conn.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }
}
