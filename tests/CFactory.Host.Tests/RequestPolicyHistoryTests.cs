using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Dashboard.Components;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class RequestPolicyHistoryTests
{
    private const string V1 = "private-policy-body-v1-31fc";
    private const string V2 = "private-policy-body-v2-31fc";
    private const string Excluded = "foreign-policy-body-531a";
    private const string Pbi = "private-pbi-6bc2";
    private const string Foreign = $"---\nkind: review\nrepos: [other]\nroles: [review]\n---\n{Excluded}\n";

    [Fact]
    public async Task Historical_policy_follows_each_request_through_inflight_edit_retry_and_reopen()
    {
        await using var h = new Harness(enabled: false, maxActiveRuns: 2);
        var folder = Path.Combine(Path.GetDirectoryName(h.DatabasePath)!, "rules");
        var v1 = Expected(V1);
        var v2 = Expected(V2);
        await h.WriteRuleAsync("policy", Markdown(V1));
        await h.WriteRuleAsync("foreign", Foreign);
        h.PanelResponse = (name, _) => name == "acceptance"
            ? """{"summary":"fine","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}"""
            : """{"summary":"fine","findings":[]}""";

        var entered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = h.Runner.Handler!;
        string? parkedWorktree = null;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "implement" && parkedWorktree is null)
            {
                parkedWorktree = request.WorkingDirectory;
                entered.SetResult(parkedWorktree);
                await release.Task.WaitAsync(ct);
            }
            if (request.Role == "review" && request.WorkingDirectory == parkedWorktree)
                return new AgentResult(false, "fixture provider error", 1, 1);
            return await answer(call, index, ct);
        };

        await h.Store.InitializeAsync();
        var a = await h.Scheduler.SubmitAsync("text", "A", Pbi, "r");
        await h.StartLoopAsync();
        long bId;
        long earlyId;
        long lateId;
        string early;
        string aTree;
        History beforeBReopen;
        try
        {
            aTree = await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var firstA = await ReadAsync(h, a.Id);
            AssertInventory(firstA, v1);
            var initial = Assert.Single(firstA.Detail.Executions, e => e.Stage == "investigate");
            earlyId = initial.Id;
            early = Capture(firstA, earlyId);
            AssertRule(firstA, earlyId, v1);
            AssertPrompt(Assert.Single(h.Runner.Requests, r => r.WorkingDirectory == aTree && r.Role == "investigate"), V1, V2);

            await h.WriteRuleAsync("policy", Markdown(V2));
            var b = await h.Scheduler.SubmitAsync("text", "B", Pbi, "r");
            bId = b.Id;
            await h.Notifier.WaitForRunStateAsync(bId, RunState.Succeeded);
            beforeBReopen = await ReadAsync(h, bId);
            AssertInventory(beforeBReopen, v2);
            Assert.NotEqual(firstA.Policy.CapturedPolicy!.Revision, beforeBReopen.Policy.CapturedPolicy!.Revision);
            var bInitial = Assert.Single(beforeBReopen.Detail.Executions, e => e.Stage == "investigate");
            AssertRule(beforeBReopen, bInitial.Id, v2);
            var bTree = beforeBReopen.Detail.WorktreePath;
            Assert.NotEqual(aTree, bTree);
            AssertPrompt(Assert.Single(h.Runner.Requests, r => r.WorkingDirectory == bTree && r.Role == "investigate"), V2, V1);

            release.TrySetResult();
            await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Failed);
            var laterA = await ReadAsync(h, a.Id);
            var review = Assert.Single(laterA.Detail.Executions, e => e.Stage == "review");
            lateId = review.Id;
            Assert.NotEqual(earlyId, lateId);
            Assert.Equal("Failed", review.State);
            AssertPrompt(Assert.Single(h.Runner.Requests, r => r.WorkingDirectory == aTree && r.Role == "review"), V1, V2);
            AssertRule(laterA, lateId, v1);
            Assert.Equal(early, Capture(laterA, earlyId));
        }
        finally { release.TrySetResult(); }

        var beforeRetry = await ReadAsync(h, a.Id);
        var callCount = h.Runner.Requests.Count;
        h.Runner.Handler = answer;
        Directory.CreateDirectory(aTree); // The fake workspace provider does not materialize the worktree.
        Assert.NotNull(await h.Scheduler.RetryAsync(a.Id, null));
        await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Succeeded);
        var beforeAReopen = await ReadAsync(h, a.Id);
        AssertInventory(beforeAReopen, v1);
        var oldIds = beforeRetry.Detail.Executions.Select(e => e.Id).ToHashSet();
        var retryReview = Assert.Single(beforeAReopen.Detail.Executions, e => !oldIds.Contains(e.Id) && e.Stage == "review");
        AssertPrompt(Assert.Single(h.Runner.Requests.Skip(callCount), r => r.Role == "review" &&
            !r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)), V1, V2);
        AssertRule(beforeAReopen, retryReview.Id, v1);
        Assert.Equal(early, Capture(beforeAReopen, earlyId));
        Assert.Equal(Capture(beforeRetry, lateId), Capture(beforeAReopen, lateId));
        foreach (var id in oldIds) Assert.Equal(Capture(beforeRetry, id), Capture(beforeAReopen, id));

        Directory.Delete(folder, recursive: true);
        await h.ReopenAsync();
        var root = Path.GetDirectoryName(h.DatabasePath)!;
        // The loopback Host guard checks the configured port, so it must match the bound port.
        await using var app = FactoryApp.Build(h.Config with { ApiPort = TestPorts.Free() }, h.Store, h.Runner, h.Workspaces,
            h.Commands, [], Path.Combine(root, "trees"), root);
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(Assert.Single(app.Urls)) };
        using var ui = new BunitContext();
        foreach (var (runId, before) in new[] { (a.Id, beforeAReopen), (bId, beforeBReopen) })
        {
            var after = await ReadAsync(h, runId);
            Assert.Equal(JsonSerializer.Serialize(before.Policy.CapturedPolicy), JsonSerializer.Serialize(after.Policy.CapturedPolicy));
            var ids = before.Detail.Executions.Select(e => e.Id).Order().ToArray();
            Assert.Equal(ids, after.Detail.Executions.Select(e => e.Id).Order());
            var httpDetail = (await http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{runId}"))!;
            Assert.Equal(JsonSerializer.Serialize(after.Policy.CapturedPolicy), JsonSerializer.Serialize(httpDetail.CapturedPolicy));
            Assert.Equal(ids, httpDetail.Executions.Select(e => e.Id).Order());
            foreach (var id in ids)
            {
                Assert.Equal(Capture(before, id), Capture(after, id));
                Assert.Equal(JsonSerializer.Serialize(after.Policy.Executions[id]),
                    JsonSerializer.Serialize(Assert.Single(httpDetail.Executions, e => e.Id == id).RequestPolicy));
            }
            var renderedBefore = Render(ui, before);
            var renderedAfter = Render(ui, after);
            Assert.Equal(renderedBefore.Markup, renderedAfter.Markup);
            Assert.Equal(after.Policy.CapturedPolicy!.Revision, renderedAfter.Find(".captured-policy-revision").TextContent);
            var inventory = renderedAfter.FindAll(".policy-inventory li").Select(e => e.TextContent).ToArray();
            Assert.Contains(inventory, text => text.Contains("foreign", StringComparison.Ordinal));
            long[] expected = runId == a.Id ? [earlyId, lateId, retryReview.Id]
                : [Assert.Single(after.Detail.Executions, e => e.Stage == "investigate").Id];
            foreach (var id in expected)
            {
                var selector = $"[data-execution-id='{id}']";
                var rule = Assert.Single(after.Policy.Executions[id].IncludedRules!);
                Assert.Equal(rule.Id, renderedAfter.Find($"{selector} .included-policy-rules .policy-rule-id").TextContent);
                Assert.Equal(rule.Revision, renderedAfter.Find($"{selector} .included-policy-rules .policy-rule-revision").TextContent);
                Assert.Contains("Local runner returned", renderedAfter.Find($"{selector} summary").TextContent);
            }
            foreach (var secret in new[] { Pbi, V1, V2, Excluded, folder, aTree })
            {
                Assert.DoesNotContain(secret, renderedAfter.Find(".policy-evidence").TextContent);
                Assert.DoesNotContain(JsonSerializer.Serialize(secret).Trim('"'), after.PolicyJson);
            }
        }
        await app.StopAsync();
    }

    private static string Markdown(string body) => $"---\nkind: coding\nrepos: [r]\nroles: [investigate, review]\n---\n{body}\n";
    private static RuleSnapshot Expected(string body) => RuleSnapshot.Capture(new RuleSet([
        RuleParser.Parse("foreign", Foreign), RuleParser.Parse("policy", Markdown(body)),
    ], []));

    private sealed record History(RunDetailDto Detail, RunPolicyDetailDto Policy, string PolicyJson,
        IReadOnlyDictionary<long, RequestPolicyReceipt> Stored);

    private static async Task<History> ReadAsync(Harness h, long runId)
    {
        // Use the two production dashboard projections; verify the inline HTTP response after reopening.
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, runId, includePolicy: false))!;
        var wire = JsonSerializer.Serialize(await DtoMapper.BuildPolicyDetailAsync(h.Store, runId));
        var policy = JsonSerializer.Deserialize<RunPolicyDetailDto>(wire)!;
        var receipts = (await h.Store.ListRequestPoliciesAsync(runId)).ToDictionary(r => r.ExecutionId);
        return new(detail, policy, wire, receipts);
    }

    private static string Capture(History h, long executionId) => JsonSerializer.Serialize(new
    {
        projected = h.Policy.Executions[executionId], stored = h.Stored.GetValueOrDefault(executionId)
    });

    private static void AssertInventory(History h, RuleSnapshot expected)
    {
        var inventory = Assert.IsType<CapturedPolicyDto>(h.Policy.CapturedPolicy);
        Assert.Equal(expected.Revision, inventory.Revision);
        Assert.Equal(expected.Inventory.Select(r => new PolicyDefinitionDto(r.Position, r.Id, r.Revision)), inventory.Definitions);
    }

    private static void AssertRule(History h, long executionId, RuleSnapshot expected)
    {
        var definition = Assert.Single(expected.Inventory, r => r.Id == "policy");
        var row = h.Stored[executionId];
        Assert.True(row.Prepared);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, row.Dispatch);
        Assert.Equal(expected.Revision, row.PolicyRevision);
        Assert.Equal(new RequestRuleReference(definition.Position, definition.Revision), Assert.Single(row.IncludedRules!));
        var policy = h.Policy.Executions[executionId];
        Assert.Equal(expected.Revision, policy.PolicyRevision);
        Assert.Equal("runner-returned", policy.Dispatch);
        Assert.Equal(new PolicyDefinitionDto(definition.Position, definition.Id, definition.Revision), Assert.Single(policy.IncludedRules!));
    }

    private static void AssertPrompt(AgentRequest request, string included, string absent)
    {
        var definition = RuleParser.Parse("policy", Markdown(included));
        Assert.Contains(RulePrompt.Block([definition]), request.Prompt);
        Assert.DoesNotContain(absent, request.Prompt);
        Assert.DoesNotContain(Excluded, request.Prompt);
    }

    private static IRenderedComponent<PolicyEvidenceBlock> Render(BunitContext ui, History h) =>
        ui.Render<PolicyEvidenceBlock>(p => p.Add(c => c.Detail, h.Detail).Add(c => c.Policy, h.Policy));
}
