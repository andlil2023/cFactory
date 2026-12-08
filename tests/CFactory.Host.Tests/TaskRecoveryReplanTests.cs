using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryReplanTests : TaskRecoveryTestBase
{
    [Theory]
    [InlineData("exhausted")]
    [InlineData("stop")]
    [InlineData("replace")]
    [InlineData("churn")]
    public async Task Blocked_repairs_persist_same_path_delta_after_correction(string outcome)
    {
        await using var h = new Harness(maxReplans: outcome == "exhausted" ? 0 : 2, maxAttempts: 4);
        var original = h.Runner.Handler!;
        var repairs = 0;
        string? id = null;
        var decisions = 0;
        string? acceptedHead = null;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && request.Prompt.Contains("<recovery_evidence>"))
            {
                decisions++;
                using var evidence = JsonDocument.Parse(request.Prompt.Split("<recovery_evidence>")[1].Split("</recovery_evidence>")[0]);
                Assert.Contains("-blocked 1", evidence.RootElement.GetProperty("repairToRepairDelta").GetString());
                Assert.Contains("+blocked 2", evidence.RootElement.GetProperty("repairToRepairDelta").GetString());
                Assert.Equal(id, evidence.RootElement.GetProperty("reportedBlockedIds")[0].GetString());
                Assert.Contains("old blocker", request.Prompt);
                acceptedHead = Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD");
                var answer = outcome == "stop" ? """{"solvable":false,"reason":"Need an operator decision"}""" : JsonSerializer.Serialize(new {
                    solvable = true, reason = "Combine the remaining tasks under one owner.", planChange = "ownership",
                    tasks = new[] { new { title = outcome == "churn" ? "Partial" : "Replacement", criteria = new[] { "AC1" }, blockerIds = new[] { id } } } });
                return new AgentResult(true, null, 1, 1, answer);
            }
            if (decisions == 1 && request.Role == "implement" && !request.Prompt.Contains("<task_review_checklist>"))
            {
                Assert.Equal("base\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                Assert.Contains(id!, request.Prompt);
            }
            if (request.Role == "implement" && request.Prompt.StartsWith("Correct only the handoff", StringComparison.Ordinal))
                return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { dispositions = new[] { new { id, status = "blocked", impediment = "Need decision" } } }));
            if (request.Role == "implement" && request.Prompt.Contains("<task_review_checklist>"))
            {
                using var checklist = JsonDocument.Parse(request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
                id = checklist.RootElement[0].GetProperty("id").GetString();
                repairs++;
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), $"blocked {repairs}\n");
                if (repairs == 1) return new AgentResult(true, null, 1, 1, "{}");
                return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { dispositions = new[] { new { id, status = "blocked", impediment = "Need decision" } } }));
            }
            if (request.Role == "implement" && id is not null && repairs == 1)
                return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { dispositions = new[] { new { id, status = "blocked", impediment = "Need decision" } } }));
            return await original(call, index, ct);
        };
        var run = await h.FailAsync(outcome == "replace" ? RunState.Succeeded : RunState.Failed);
        var gates = (await h.Store.ListFeedbackAsync(run.Id, "implement", 2)).Where(f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason).Select(f => f.Feedback).ToArray();
        Assert.Equal(2, gates.Length);
        Assert.NotNull(gates[0].BlockedCandidateTree);
        Assert.Equal(gates[0].ReviewExecutionId, gates[1].ReviewExecutionId);
        Assert.Equal("changed", gates[1].BlockedComparison);
        Assert.Contains("-blocked 1", gates[1].BlockedRepairDelta);
        Assert.Contains("+blocked 2", gates[1].BlockedRepairDelta);
        Assert.Equal(outcome == "churn" ? 4 : 2, repairs);
        Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task == 2);
        Assert.Equal(outcome == "exhausted" ? 0 : 1, decisions);
        Assert.Equal(decisions, (await h.Store.ListReplansAsync(run.Id)).Count);
        if (decisions > 0) Assert.Equal(acceptedHead, (await h.Store.ListTasksAsync(run.Id)).Single(t => t.Number == 1).CommitSha);
        if (outcome == "churn") Assert.Contains("already used", run.FailureReason);
        if (outcome == "exhausted") Assert.Contains("budget exhausted", run.FailureReason);
        if (outcome is "stop" or "exhausted") Assert.Equal(2, h.Commands.Requests.Count);
        if (outcome == "replace")
        {
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task > 3 && r.Approved);
            Assert.True(h.Commands.Requests.Count > 2);
        }
    }

    [Theory]
    [InlineData("green", "replace", true)]
    [InlineData("final-failure", "replace", true)]
    [InlineData("last-check-failure", "replace", true)]
    [InlineData("no-checks", "replace", true)]
    [InlineData("green", "unsolvable", true)]
    [InlineData("green", "empty", true)]
    [InlineData("green", "empty", false)]
    [InlineData("green", "tampered", true)]
    [InlineData("green", "unchanged", true)]
    public async Task Automatic_replan_retains_only_verified_work_and_cleans_up_without_replacements(
        string verification, string outcome, bool acceptedTask)
    {
        await using var h = new Harness(maxReplans: 1, verify: verification != "no-checks", twoBlockers: true);
        if (verification != "no-checks")
            h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
        if (verification is "final-failure" or "last-check-failure")
            h.Commands.On(verification == "final-failure" ? "check" : "check-more",
                FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1), FakeCommand.Pass());
        var original = h.Runner.Handler!;
        string? replanPrompt = null;
        string? head = null;
        var replacementPrompts = new List<string>();
        var replacing = false;
        var checksAtDispatch = 0;
        var decisions = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && request.Prompt.Contains("\"solvable\"", StringComparison.Ordinal))
            {
                replanPrompt = request.Prompt;
                head = Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD");
                Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                Assert.Equal(acceptedTask, File.Exists(Path.Combine(request.WorkingDirectory, "accepted.txt")));
                replacing = true;
                if (outcome == "tampered") File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), "not what was verified");
                var review = (await h.Store.ListReviewsAsync(1)).Last(r => !r.Approved);
                var ids = new[] { $"R{review.ExecutionId}-B1", $"R{review.ExecutionId}-B2" };
                var split = verification is "green" or "no-checks";
                // The first proposal silently drops the second current blocker. Correction must name it.
                decisions++;
                if (verification == "green" && outcome == "replace" && decisions == 1)
                    return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { solvable = true, planChange = "ownership",
                        reason = "Assign one fix", tasks = new[] { new { title = "Only one", criteria = new[] { "AC1" }, blockerIds = ids[..1] } } }));
                var json = outcome switch
                {
                    "unchanged" => JsonSerializer.Serialize(new { solvable = true, planChange = "scope", reason = "Retry.",
                        tasks = new[] { new { title = "Renamed", criteria = new[] { "AC1" }, blockerIds = ids },
                            new { title = "Renamed again", criteria = new[] { "AC1" }, blockerIds = Array.Empty<string>() } } }),
                    "unsolvable" => """{"solvable":false,"reason":"Which deployment is authoritative?"}""",
                    "empty" => """{"solvable":true,"reason":"committed code meets AC1","tasks":[],"met":["AC1"]}""",
                    _ => JsonSerializer.Serialize(new { solvable = true, planChange = "ownership", reason = "Separate implementation and edge-case evidence.",
                        tasks = new[] { new { title = "Replacement", criteria = new[] { "AC1" }, blockerIds = split ? ids[..1] : ids },
                            new { title = "Later", criteria = split ? new[] { "AC1" } : Array.Empty<string>(), blockerIds = split ? ids[1..] : Array.Empty<string>() } } })
                };
                return new AgentResult(true, null, 1, 1, json);
            }
            if (replacing && request.Role == "implement")
            {
                replacementPrompts.Add(request.Prompt);
                if (replacementPrompts.Count == 1)
                {
                    var retained = verification == "green";
                    Assert.Equal(retained ? "partial 2\n" : "base\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                    Assert.Equal(retained, File.Exists(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    if (retained) Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    Assert.Equal(head, Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD"));
                    checksAtDispatch = h.Commands.Requests.Count;
                }
                File.WriteAllText(Path.Combine(request.WorkingDirectory, $"replacement-{replacementPrompts.Count}.txt"), "done\n");
                return new AgentResult(true, null, 1, 1, "done");
            }
            if (replacing && request.Role == "review")
                return new AgentResult(true, null, 1, 1, request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
                    ? """{"summary":"accepted","criteria":[{"id":"AC1","met":true,"reason":"proof"}],"findings":[]}""" : Pass);
            if (!acceptedTask && request.Role == "investigate")
                return new AgentResult(true, null, 1, 1,
                    """{"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],"tasks":[{"title":"Partial","criteria":["AC1"]}]}""");
            return await original(call, index, ct);
        };

        var expected = outcome == "replace" ? RunState.Succeeded : RunState.Failed;
        var run = await h.FailAsync(expected);
        Assert.NotNull(replanPrompt);
        if (acceptedTask)
            Assert.Equal((await h.Store.ListTasksAsync(run.Id)).First(t => t.Number == 1).CommitSha, head);
        if (outcome == "tampered")
        {
            Assert.Contains("checkpoint is stale", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Empty(replacementPrompts);
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            return;
        }
        if (outcome is "empty" or "unchanged")
        {
            if (outcome == "unchanged") Assert.Contains("unchanged obligations and owners", replanPrompt);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "replan"));
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            Assert.Empty(replacementPrompts);
            Assert.True(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            return;
        }
        if (outcome == "unsolvable")
        {
            Assert.Contains("Which deployment is authoritative?", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Empty(Harness.Git(run.WorktreePath!, "status", "--porcelain", "--untracked-files=all"));
            Assert.Equal(head, Harness.Git(run.WorktreePath!, "rev-parse", "HEAD"));
            Assert.Equal("base\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "seed.txt")));
            Assert.False(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            return;
        }
        Assert.Equal(2, replacementPrompts.Count);
        Assert.DoesNotContain("<replan_handoff>", replacementPrompts[1]);
        if (verification != "no-checks") Assert.True(h.Commands.Requests.Count >= checksAtDispatch + 4);
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task == 2 && r.Reviewer is null).OrderBy(r => r.ExecutionId).ToList();
        foreach (var task in new[] { 4, 5 })
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task && r.Reviewer is null);
        if (verification == "green")
        {
            Assert.Equal(2, reviews.Count);
            foreach (var prompt in new[] { replanPrompt!, replacementPrompts[0] })
            {
                Assert.Contains("uncommitted work", prompt);
                Assert.Contains("seed.txt", prompt);
                Assert.Contains("partial.txt", prompt);
                Assert.Contains($"R{reviews[^1].ExecutionId}-B1", prompt);
                Assert.DoesNotContain("changes were discarded", prompt);
                Assert.DoesNotContain("will not survive that reset", prompt);
            }
            var evidence = replanPrompt!.Split("<recovery_evidence>")[1].Split("</recovery_evidence>")[0];
            Assert.DoesNotContain($"R{reviews[0].ExecutionId}-B1", evidence);
            Assert.DoesNotContain("advice only", evidence);
            for (var i = 0; i < 2; i++)
            {
                var own = $"R{reviews[^1].ExecutionId}-B{i + 1}";
                Assert.Contains(own, replacementPrompts[i]);
                Assert.DoesNotContain($"R{reviews[^1].ExecutionId}-B{2 - i}", replacementPrompts[i]);
                Assert.Equal(own, Assert.Single((await h.Store.ListTasksAsync(run.Id))[3 + i].AssignedBlockers!).Id);
            }
            Assert.Equal(2, decisions);
            Assert.Contains($"unassigned blockers: R{reviews[^1].ExecutionId}-B2", replanPrompt);
            Assert.Contains("If you return replacement tasks", replanPrompt);
            Assert.Contains("Plan only the remaining work", replanPrompt);
        }
        else Assert.DoesNotContain("<replan_handoff>", replacementPrompts[0]);
    }
}
