using System.Text.Json;
using CFactory.Core;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class PlanningRuleDispatchTests
{
    private const string Both = "both-planners-marker";
    private const string Initial = "initial-only-marker";
    private const string Replacement = "replacement-only-marker";
    private const string CommitBoundaryRuleMarker = "What can the implementer demonstrate before activation?";
    private const string Reject = """{"summary":"blocked","findings":[{"severity":"must","criterion":"AC2","criterionEvidence":{"kind":"defect","trigger":"The behavior is used","failure":"The required result is missing"},"file":"a.cs","line":1,"problem":"missing behavior","fix":"repair","planConflict":{"task":1,"owner":null,"prerequisite":"Initial storage migration","whyBefore":"Existing records cannot be read until a separate migration is prepared."}}]}""";
    private const string Stop = """{"solvable":false,"reason":"Need an operator decision"}""";
    private static bool IsReplacement(AgentRequest r) => r.Role == "investigate" && r.Prompt.Contains("<previous_attempts>", StringComparison.Ordinal);
    private static string Rule(string roles, string body) => $"---\nkind: coding\nseverity: must\nrepos: [r]\nroles: [{roles}]\n---\n{body}\n";
    private static AgentResult Response(string text) => new(true, null, 1, 1, text);
    private static AgentResult Repair(AgentRequest r)
    {
        using var checklist = JsonDocument.Parse(r.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        return Response(JsonSerializer.Serialize(new { dispositions = checklist.RootElement.EnumerateArray().Select(e => new { id = e.GetProperty("id").GetString(), status = "addressed", change = "Repair", reference = "fixture" }).ToArray() }));
    }

    private static AgentResult ReplacementPlan(AgentRequest request)
    {
        using var evidence = JsonDocument.Parse(request.Prompt.Split("<recovery_evidence>")[1].Split("</recovery_evidence>")[0]);
        var ids = evidence.RootElement.GetProperty("outstandingBlockers").EnumerateArray().Select(b => b.GetProperty("id").GetString()).ToArray();
        return Response(JsonSerializer.Serialize(new {
            solvable = true, reason = "Split preparation from the blocker repair", planChange = "ownership",
            tasks = new object[] {
                new { title = "Preparation", description = "Prepare the storage migration", criteria = new[] { "AC2" } },
                new { title = "Replacement fixture-free task", description = "Complete the repair", criteria = new[] { "AC2" }, blockerIds = ids }
            }
        }));
    }

    private static Task<string> ReadCommitBoundaryRuleAsync() =>
        File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "commit-boundaries.md"));

    [Fact]
    public async Task Planning_stages_receive_only_their_repository_scoped_rules()
    {
        await using var h = new Harness(enabled: false, maxAttempts: 2, maxReplans: 1);
        h.Config.Repos["other"] = new RepoConfig { Path = Path.Combine(Path.GetDirectoryName(h.DatabasePath)!, "other"), Review = true, Investigate = true, Verify = [new VerifyCommand { Name = "verify", Command = "check" }] };
        var boundaryRule = await ReadCommitBoundaryRuleAsync();
        Assert.Contains(CommitBoundaryRuleMarker, boundaryRule, StringComparison.Ordinal);
        await h.WriteRuleAsync("commit-boundaries", boundaryRule);
        await h.WriteRuleAsync("both", Rule("investigate, replan", Both));
        await h.WriteRuleAsync("initial", Rule("investigate", Initial));
        await h.WriteRuleAsync("replacement", Rule("replan", Replacement));
        var answer = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) => IsReplacement(call.Request) ? ReplacementPlan(call.Request)
            : call.Request.Role == "review" ? Response(Reject) : call.Request.Role == "implement" && call.Request.Prompt.Contains("<task_review_checklist>") ? Repair(call.Request) : await answer(call, index, ct);
        await h.Store.InitializeAsync();
        var included = await h.Scheduler.SubmitAsync("text", "included", "PBI", "r");
        var excluded = await h.Scheduler.SubmitAsync("text", "excluded", "PBI", "other");
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(included.Id, RunState.Failed);
        await h.Notifier.WaitForRunStateAsync(excluded.Id, RunState.Failed);
        foreach (var run in new[] { included, excluded })
        {
            var tree = (await h.Store.GetRunAsync(run.Id))!.WorktreePath;
            var requests = h.Runner.Requests.Where(r => r.WorkingDirectory == tree).ToArray();
            var initial = Assert.Single(requests, r => r.Role == "investigate" && !IsReplacement(r));
            var replacement = Assert.Single(requests, IsReplacement);
            var snapshot = await h.Store.GetRuleSnapshotAsync(run.Id);
            Assert.NotNull(snapshot);
            var guidance = Assert.Single(snapshot.Definitions.Rules, rule => rule.Id == "commit-boundaries").Text;
            Assert.Contains(CommitBoundaryRuleMarker, guidance, StringComparison.Ordinal);
            Assert.All(new[] { initial, replacement }, r => {
                Assert.Equal("investigate", r.Role);
                Assert.Equal(ToolProfile.WorktreeRead, r.Tools);
                Assert.Contains(guidance, r.Prompt, StringComparison.Ordinal);
            });
            Assert.Single(await h.Store.ListReplansAsync(run.Id));
            Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Replacement fixture-free task");
            var applies = run.Id == included.Id;
            foreach (var (request, both, first, second) in new[] { (initial, applies, applies, false), (replacement, applies, false, applies) })
            {
                Assert.Equal(both, request.Prompt.Contains(Both));
                Assert.Equal(first, request.Prompt.Contains(Initial));
                Assert.Equal(second, request.Prompt.Contains(Replacement));
            }
            var nonPlanning = requests.Where(r => r.Role is "implement" or "review").ToArray();
            Assert.Contains(nonPlanning, r => r.Role == "implement");
            Assert.Contains(nonPlanning, r => r.Role == "review");
            Assert.All(nonPlanning, r => {
                Assert.DoesNotContain(CommitBoundaryRuleMarker, r.Prompt, StringComparison.Ordinal);
                Assert.DoesNotContain(Both, r.Prompt); Assert.DoesNotContain(Initial, r.Prompt); Assert.DoesNotContain(Replacement, r.Prompt);
            });
        }
    }

    [Fact]
    public async Task Running_host_captures_edits_for_new_runs_but_not_inflight_replanning()
    {
        await using var h = new Harness(enabled: false, maxActiveRuns: 2, maxAttempts: 2);
        await h.WriteRuleAsync("policy", Rule("investigate, replan", "policy-v1"));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? aTree = null;
        var answer = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) => {
            var r = call.Request;
            if (r.Role == "investigate" && aTree is null) aTree = r.WorkingDirectory;
            if (r.Role == "implement" && r.WorkingDirectory == aTree) { entered.TrySetResult(); await release.Task.WaitAsync(ct); }
            if (IsReplacement(r)) return Response(Stop);
            if (r.Role == "review") return Response(Reject);
            if (r.Role == "implement" && r.Prompt.Contains("<task_review_checklist>")) return Repair(r);
            return await answer(call, index, ct);
        };
        await h.Store.InitializeAsync();
        var a = await h.Scheduler.SubmitAsync("text", "A", "PBI", "r");
        await h.StartLoopAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try {
            await entered.Task.WaitAsync(timeout.Token);
            await h.WriteRuleAsync("policy", Rule("investigate, replan", "policy-v2"));
            var b = await h.Scheduler.SubmitAsync("text", "B", "PBI", "r");
            await h.Notifier.WaitForRunStateAsync(b.Id, RunState.Failed);
            var bTree = (await h.Store.GetRunAsync(b.Id))!.WorktreePath;
            Assert.NotEqual(aTree, bTree);
            release.TrySetResult();
            await h.Notifier.WaitForRunStateAsync(a.Id, RunState.Failed);
            var aRequests = h.Runner.Requests.Where(r => r.WorkingDirectory == aTree).ToArray();
            var aInitial = Assert.Single(aRequests, r => r.Role == "investigate" && !IsReplacement(r));
            var aReplacement = Assert.Single(aRequests, IsReplacement);
            var bInitial = Assert.Single(h.Runner.Requests, r => r.WorkingDirectory == bTree && r.Role == "investigate" && !IsReplacement(r));
            foreach (var r in new[] { aInitial, aReplacement }) { Assert.Contains("policy-v1", r.Prompt); Assert.DoesNotContain("policy-v2", r.Prompt); }
            Assert.Contains("policy-v2", bInitial.Prompt); Assert.DoesNotContain("policy-v1", bInitial.Prompt);
        } finally { release.TrySetResult(); }
    }
}
