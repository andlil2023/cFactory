using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;
using RecordingRunner = CFactory.Core.Tests.FakeAgentRunner;

namespace CFactory.Host.Tests;

public sealed class RequestPolicyStoreTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task Detail_resolves_only_receipted_policy_and_keeps_legacy_history_after_upgrade()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = (SqliteRunStore)factory.Store;
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repo", failureReason: "original failure");
        var legacy = await store.AddExecutionAsync(run.Id, "review", "review", "old-model", attempt: 2, task: 3);
        await store.FinishExecutionAsync(legacy.Id, ExecutionState.Succeeded, 8, 4, null);
        await store.AddReviewAsync(run.Id, new Review(2, legacy.Id, true, "legacy verdict", ["tied"], [], default, 3));
        await store.AppendOutputAsync(legacy.Id, "system", "rules: tied");
        var rule = new Rule("tied", RuleKind.Review, RuleSeverity.Must, [], [], "first");
        var snapshot = await store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(new RuleSet([
            rule, rule with { Text = "second" }, rule with { Id = "unused" }, rule with { Id = "unused" },
        ], [])));

        // The last pre-receipt layout already had snapshots and review/log history.
        await ExecuteAsync(factory, "DROP TABLE request_policy_receipts");
        var beforeUpgrade = await DetailAsync(factory, run.Id);
        Assert.Equal(snapshot.Revision, beforeUpgrade.CapturedPolicy!.Revision);
        Assert.Equal("unknown", Policy(beforeUpgrade, legacy.Id).Dispatch);
        await using var upgraded = new SqliteRunStore(Database(factory), TimeProvider.System);
        await upgraded.InitializeAsync();
        Assert.Empty(await upgraded.ListRequestPoliciesAsync(run.Id));

        var other = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var otherSnapshot = await store.CaptureRuleSnapshotAsync(other.Id, RuleSnapshot.Capture(new RuleSet([rule], [])));
        var mismatched = await RecordAsync(store, run.Id, otherSnapshot.Revision, [Ref(otherSnapshot, 0)]);
        var wrongDefinition = await RecordAsync(store, run.Id, snapshot.Revision, [Ref(snapshot, 1) with { Position = 0 }]);
        var pending = await RecordAsync(store, run.Id, snapshot.Revision, [Ref(snapshot, 1), Ref(snapshot, 0), Ref(snapshot, 1)],
            reviewer: "quality", round: 2, stage: "review:quality#2");
        var ambiguous = await RecordAsync(store, run.Id, snapshot.Revision, [Ref(snapshot, 2)], RequestDispatchEvidence.RunnerReturned);
        Assert.Equal(Ref(snapshot, 2).Revision, Ref(snapshot, 3).Revision);
        await ExecuteAsync(factory, $$"""
            UPDATE request_policy_receipts SET included_rules = '[{"Position":2,"Position":3,"Revision":"{{Ref(snapshot, 2).Revision}}"}]'
            WHERE execution_id = $id
            """, ambiguous);

        // Recovery can fail an execution without establishing that its prepared request reached the runner.
        await store.FinishExecutionAsync(pending, ExecutionState.Failed, 0, 0, "interrupted");
        var empty = await RecordAsync(store, run.Id, snapshot.Revision, [], RequestDispatchEvidence.RunnerReturned);
        var failed = await RecordAsync(store, run.Id, snapshot.Revision, null, RequestDispatchEvidence.NotDispatched, prepared: false);
        var check = await store.AddExecutionAsync(run.Id, "verify", "factory", "");

        var detail = await DetailAsync(factory, run.Id);
        Assert.Equal("original failure", detail.Run.FailureReason);
        Assert.Equal("legacy verdict", Assert.Single(detail.Reviews!).Summary);
        Assert.Equal("rules: tied", Assert.Single(detail.Output).Text);
        var original = Assert.Single(detail.Executions, e => e.Id == legacy.Id);
        Assert.Equal(("old-model", "Succeeded", 8, 4, 2, (int?)3),
            (original.Model, original.State, original.InputTokens, original.OutputTokens, original.Attempt, original.Task));
        var inventory = Assert.IsType<CapturedPolicyDto>(detail.CapturedPolicy);
        Assert.Equal(snapshot.Revision, inventory.Revision);
        Assert.Equal(snapshot.Inventory.Select(r => new PolicyDefinitionDto(r.Position, r.Id, r.Revision)), inventory.Definitions);
        Assert.Equal(new RequestPolicyDto(null, "unknown", null, null), Policy(detail, legacy.Id));
        Assert.Equal(new RequestPolicyDto(true, "intent-recorded", null, null), Policy(detail, mismatched));
        Assert.Equal(new RequestPolicyDto(true, "intent-recorded", snapshot.Revision, null), Policy(detail, wrongDefinition));
        Assert.Equal(new RequestPolicyDto(true, "runner-returned", snapshot.Revision, null), Policy(detail, ambiguous));
        var intent = Policy(detail, pending);
        Assert.Equal((true, "intent-recorded", snapshot.Revision, "quality", 2),
            (intent.Prepared!.Value, intent.Dispatch, intent.PolicyRevision, intent.Reviewer, intent.Round!.Value));
        Assert.Equal(new[] { inventory.Definitions[1], inventory.Definitions[0], inventory.Definitions[1] }, intent.IncludedRules!);
        Assert.Equal("runner-returned", Policy(detail, empty).Dispatch);
        Assert.Empty(Policy(detail, empty).IncludedRules!);
        Assert.Equal(new RequestPolicyDto(false, "not-dispatched", snapshot.Revision, null), Policy(detail, failed));
        Assert.Equal(new RequestPolicyDto(null, "not-applicable", null, null), Policy(detail, check.Id));
        Assert.DoesNotContain(await store.ListRequestPoliciesAsync(run.Id), r => r.ExecutionId == legacy.Id || r.ExecutionId == check.Id);

        // Old detail responses have neither add-on. Their existing fields still deserialize unchanged.
        var oldResponse = JsonSerializer.SerializeToNode(detail, Json)!.AsObject();
        oldResponse.Remove("capturedPolicy");
        foreach (var execution in oldResponse["executions"]!.AsArray()) execution!.AsObject().Remove("requestPolicy");
        var fromOldHost = oldResponse.Deserialize<RunDetailDto>(Json)!;
        Assert.Null(fromOldHost.CapturedPolicy);
        Assert.Equal(original with { RequestPolicy = null }, Assert.Single(fromOldHost.Executions, e => e.Id == legacy.Id));
    }

    [Theory]
    [InlineData("format_version = 999")]
    [InlineData("payload = x'7B'")]
    public async Task Detail_distinguishes_empty_capture_absence_and_unavailable_evidence(string invalidSnapshot)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = (SqliteRunStore)factory.Store;
        var repo = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var emptyCapture = await store.CaptureRuleSnapshotAsync(repo.Id, RuleSnapshot.Capture(RuleSet.Empty));
        var unsupported = await RecordAsync(store, repo.Id, emptyCapture.Revision, [], RequestDispatchEvidence.RunnerReturned);
        var corruptList = await RecordAsync(store, repo.Id, emptyCapture.Revision, [], RequestDispatchEvidence.RunnerReturned);
        var dangling = await RecordAsync(store, repo.Id, emptyCapture.Revision, [new RequestRuleReference(0, emptyCapture.Revision)]);
        var corruptDispatch = await RecordAsync(store, repo.Id, emptyCapture.Revision, []);
        var corruptPreparation = await RecordAsync(store, repo.Id, emptyCapture.Revision, [], RequestDispatchEvidence.RunnerReturned);
        var contradictory = await RecordAsync(store, repo.Id, emptyCapture.Revision, [], RequestDispatchEvidence.RunnerReturned);
        await ExecuteAsync(factory, """
            PRAGMA ignore_check_constraints = ON;
            UPDATE request_policy_receipts SET prepared = 'damaged' WHERE execution_id = $id;
            """, corruptPreparation);
        await ExecuteAsync(factory, "UPDATE request_policy_receipts SET prepared = 0 WHERE execution_id = $id", contradictory);
        await ExecuteAsync(factory, "UPDATE request_policy_receipts SET format_version = 999 WHERE execution_id = $id", unsupported);
        await ExecuteAsync(factory, "UPDATE request_policy_receipts SET included_rules = '{broken' WHERE execution_id = $id", corruptList);
        await ExecuteAsync(factory, "UPDATE request_policy_receipts SET dispatch = 'unknown format' WHERE execution_id = $id", corruptDispatch);

        var summary = await factory.SeedRunAsync(RunState.Succeeded);
        var row = await store.AddExecutionAsync(summary.Id, "summarise", "summarise", "fixture");
        await store.SaveRequestPolicyAsync(new(row.Id, true, RequestDispatchEvidence.RunnerReturned, null, []));
        var absent = await DetailAsync(factory, summary.Id);
        Assert.Null(absent.CapturedPolicy);
        Assert.Null(Policy(absent, row.Id).PolicyRevision);
        Assert.Empty(Policy(absent, row.Id).IncludedRules!);

        var detail = await DetailAsync(factory, repo.Id);
        Assert.Equal(emptyCapture.Revision, detail.CapturedPolicy!.Revision);
        Assert.Empty(detail.CapturedPolicy.Definitions);
        Assert.Equal(new RequestPolicyDto(null, "unknown", null, null), Policy(detail, unsupported));
        Assert.Equal(new RequestPolicyDto(true, "runner-returned", emptyCapture.Revision, null), Policy(detail, corruptList));
        Assert.Equal(new RequestPolicyDto(true, "intent-recorded", emptyCapture.Revision, null), Policy(detail, dangling));
        Assert.Equal("unknown", Policy(detail, corruptDispatch).Dispatch);
        Assert.Empty(Policy(detail, corruptDispatch).IncludedRules!);
        Assert.Equal(new RequestPolicyDto(null, "runner-returned", emptyCapture.Revision, null), Policy(detail, corruptPreparation));
        Assert.Equal(new RequestPolicyDto(null, "unknown", emptyCapture.Revision, null), Policy(detail, contradictory));

        await ExecuteAsync(factory, $"UPDATE rule_snapshots SET {invalidSnapshot} WHERE run_id = $id", repo.Id);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.GetRuleSnapshotAsync(repo.Id));
        var badCapture = await DetailAsync(factory, repo.Id);
        Assert.Null(badCapture.CapturedPolicy);
        Assert.Equal(new RequestPolicyDto(true, "runner-returned", null, null), Policy(badCapture, corruptList));
        Assert.Null(Policy(badCapture, corruptDispatch).IncludedRules);
    }

    [Fact]
    public async Task Provider_failure_detail_and_receipts_keep_private_prompt_data_out_of_policy_metadata_and_output()
    {
        var runner = new RecordingRunner { AnswersInvestigation = false };
        runner.Script(new AgentResult(false, "provider failure", 5, 2));
        var notifier = new RecordingNotifier();
        await using var factory = await TestFactory.StartAsync(runner,
            repos: new() { ["repo"] = new RepoConfig { Path = Path.GetTempPath(), Investigate = true } },
            notifiers: _ => [notifier]);
        var store = (SqliteRunStore)factory.Store;
        var folder = Path.Combine(factory.Directory, "rules");
        Directory.CreateDirectory(folder);
        var ruleFile = Path.Combine(folder, "recorded.md");
        const string privateBody = "private-rule-body-8e61";
        const string privateValue = "expanded-environment-value-27b2";
        const string privatePbi = "private-prompt-pbi-94eb";
        await File.WriteAllTextAsync(ruleFile, $"---\nkind: coding\nroles: [investigate]\n---\n{privateBody} {privateValue}");
        using var submitted = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", "fixture", privatePbi, "repo"));
        submitted.EnsureSuccessStatusCode();
        var run = (await submitted.Content.ReadFromJsonAsync<RunDto>())!;
        await notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var snapshot = (await store.GetRuleSnapshotAsync(run.Id))!;
        var request = Assert.Single(runner.Requests);
        Assert.Contains(privateBody, request.Prompt);
        Assert.Contains(privateValue, request.Prompt);
        Assert.Contains(privatePbi, request.Prompt);
        Directory.Delete(folder, recursive: true);

        var wire = JsonNode.Parse(await factory.Http.GetStringAsync($"/api/runs/{run.Id}"))!.AsObject();
        var detail = wire.Deserialize<RunDetailDto>(Json)!;
        var execution = Assert.Single(detail.Executions, e => e.Stage == "investigate");
        Assert.Equal(("Failed", "provider failure", 5, 2), (execution.State, execution.Error, execution.InputTokens, execution.OutputTokens));
        var policy = Policy(detail, execution.Id);
        Assert.Equal("runner-returned", policy.Dispatch);
        Assert.Equal(snapshot.Revision, policy.PolicyRevision);
        var definition = Assert.Single(detail.CapturedPolicy!.Definitions);
        Assert.Equal(definition, Assert.Single(policy.IncludedRules!));

        await using var conn = Connection(factory);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM request_policy_receipts";
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        var stored = string.Join(" ", Enumerable.Range(0, reader.FieldCount).Select(i => reader.GetValue(i)));
        Assert.False(await reader.ReadAsync());
        var wireExecution = Assert.Single(wire["executions"]!.AsArray(), e => e!["id"]!.GetValue<long>() == execution.Id)!;
        var published = $"{wire["capturedPolicy"]!.ToJsonString()} {wireExecution["requestPolicy"]!.ToJsonString()}";
        var logs = string.Join("\n", detail.Output.Select(o => o.Text));
        foreach (var marker in new[] { privateBody, privateValue, privatePbi, folder, ruleFile })
        {
            var escaped = JsonSerializer.Serialize(marker, Json).Trim('"');
            Assert.DoesNotContain(marker, stored);
            Assert.DoesNotContain(escaped, stored);
            Assert.DoesNotContain(escaped, published);
            Assert.DoesNotContain(marker, logs);
        }
    }

    [Theory]
    [InlineData("reviewer = 'C:\\private\\policy-reviewer-path'", "policy-reviewer-path")]
    [InlineData("reviewer = 'security'", "security")]
    [InlineData("review_round = 3", null)]
    public async Task Detail_withholds_mismatched_panel_attribution_without_losing_policy(string update, string? privateMarker)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = (SqliteRunStore)factory.Store;
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var capture = await store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(RuleSet.Empty));
        var execution = await RecordAsync(store, run.Id, capture.Revision, [], RequestDispatchEvidence.RunnerReturned,
            reviewer: "quality", round: 2, stage: "review:quality#2");
        await ExecuteAsync(factory, $"UPDATE request_policy_receipts SET {update} WHERE execution_id = $id", execution);

        var wire = await factory.Http.GetStringAsync($"/api/runs/{run.Id}");
        if (privateMarker is not null) Assert.DoesNotContain(privateMarker, wire);
        var policy = Policy(JsonSerializer.Deserialize<RunDetailDto>(wire, Json)!, execution);
        Assert.Null(policy.Reviewer);
        Assert.Null(policy.Round);
        Assert.True(policy.Prepared);
        Assert.Equal("runner-returned", policy.Dispatch);
        Assert.Equal(capture.Revision, policy.PolicyRevision);
        Assert.Empty(policy.IncludedRules!);
    }

    [Fact]
    public async Task Overlapping_panel_returns_keep_both_sqlite_policy_receipts_after_reopen()
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false,
            reviewers: [new() { Name = "acceptance" }, new() { Name = "code-quality" }]);
        // The lock is released by both writers reaching SQLite, not by elapsed time. Keep that
        // sequence independent of CI scheduling and use the real-time waits below as watchdogs.
        var policyTime = new FakeTimeProvider();
        h.Scheduler.PolicyWriteTimeProvider = policyTime;
        h.Store.PolicyWriteTimeProvider = policyTime;
        const string markdown = "---\nkind: review\nroles: [review]\n---\nPanel policy marker.\n";
        await h.WriteRuleAsync("panel", markdown);
        h.PanelResponse = (name, _) => name == "acceptance"
            ? """{"summary":"fine","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}"""
            : """{"summary":"fine","findings":[]}""";
        await h.Store.InitializeAsync();
        await using var competingWriter = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath }.ToString());
        await competingWriter.OpenAsync();
        SqliteTransaction? heldWrite = null;
        var bothMayReturn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contentionObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contended = new HashSet<long>();
        var entered = 0;
        var answer = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var result = await answer(call, index, ct);
            if (!call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)) return result;
            if (Interlocked.Increment(ref entered) == 2)
            {
                lock (contended)
                {
                    // Both agents entered after preparation. Hold an independent writer across both
                    // first return writes, then release on observed contention, not on a timer.
                    if (!bothMayReturn.Task.IsCanceled)
                    {
                        heldWrite = competingWriter.BeginTransaction(deferred: false);
                        bothMayReturn.SetResult();
                    }
                }
            }
            await bothMayReturn.Task.WaitAsync(ct);
            return result;
        };
        h.Store.OnRequestPolicyWriteContention = receipt =>
        {
            if (receipt is not { Dispatch: RequestDispatchEvidence.RunnerReturned, Round: 1 }) return;
            lock (contended)
            {
                if (contended.Add(receipt.ExecutionId) && contended.Count == 2 && heldWrite is not null)
                {
                    heldWrite.Rollback();
                    contentionObserved.SetResult();
                }
            }
        };

        Run run;
        try
        {
            run = await h.BeginAsync();
            await contentionObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        }
        finally
        {
            lock (contended)
            {
                bothMayReturn.TrySetCanceled();
                heldWrite?.Dispose();
                heldWrite = null;
            }
            // Also expire outstanding journal budgets if a watchdog fired before the writers completed.
            policyTime.Advance(TimeSpan.FromSeconds(1));
        }

        await h.ReopenAsync();
        var capture = (await h.Store.GetRuleSnapshotAsync(run.Id))!;
        var definition = Assert.Single(capture.Inventory);
        var rows = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => ReviewPanelStep.IsReviewerExecution(e, 1)).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Equal(rows.Select(e => e.Id).Order(), contended.Order());
        var receipts = await h.Store.ListRequestPoliciesAsync(run.Id);
        var requests = h.Runner.Requests.Where(r => r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, requests.Length);
        foreach (var reviewer in new[] { "acceptance", "code-quality" })
        {
            var request = Assert.Single(requests, r => r.Prompt.Contains($"You are the {reviewer} reviewer", StringComparison.Ordinal));
            Assert.Contains(RulePrompt.Block([RuleParser.Parse("panel", markdown)]), request.Prompt);
            var row = Assert.Single(rows, e => e.Stage == $"review:{reviewer}#1");
            Assert.Equal(ExecutionState.Succeeded, row.State);
            var receipt = Assert.Single(receipts, r => r.ExecutionId == row.Id);
            Assert.True(receipt.Prepared);
            Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
            Assert.Equal((reviewer, (int?)1, capture.Revision), (receipt.Reviewer, receipt.Round, receipt.PolicyRevision));
            Assert.Equal(new RequestRuleReference(definition.Position, definition.Revision), Assert.Single(receipt.IncludedRules!));
        }
    }

    private static RequestRuleReference Ref(RuleSnapshot snapshot, int position) => new(position, snapshot.Inventory[position].Revision);

    private static async Task<long> RecordAsync(SqliteRunStore store, long run, string revision, IReadOnlyList<RequestRuleReference>? rules,
        RequestDispatchEvidence dispatch = RequestDispatchEvidence.IntentRecorded, bool prepared = true, string? reviewer = null, int? round = null,
        string stage = "review")
    {
        var execution = await store.AddExecutionAsync(run, stage, "review", "fixture");
        await store.SaveRequestPolicyAsync(new(execution.Id, prepared, dispatch, revision, rules, reviewer, round));
        return execution.Id;
    }

    private static RequestPolicyDto Policy(RunDetailDto detail, long id) =>
        Assert.IsType<RequestPolicyDto>(Assert.Single(detail.Executions, e => e.Id == id).RequestPolicy);

    private static async Task<RunDetailDto> DetailAsync(TestFactory factory, long id) =>
        (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!;

    private static string Database(TestFactory factory) => Path.Combine(factory.Directory, "factory.db");

    private static SqliteConnection Connection(TestFactory factory) => new(new SqliteConnectionStringBuilder
    {
        DataSource = Database(factory), Pooling = false,
    }.ToString());

    private static async Task ExecuteAsync(TestFactory factory, string sql, long? id = null)
    {
        await using var conn = Connection(factory);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (id is not null) cmd.Parameters.AddWithValue("$id", id.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
