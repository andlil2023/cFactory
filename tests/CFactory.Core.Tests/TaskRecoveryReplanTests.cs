using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryReplanTests
{
    [Fact]
    public async Task Unreadable_decision_consumes_one_lifetime_slot_across_reopen_and_operator_retry()
    {
        await using var h = new TaskRecoveryHarness(replanScenario: true, maxReplans: 1);
        // The script returns investigation JSON without a solvable decision for both attempts.
        var failed = await h.FailAsync();
        var attempts = (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").ToArray();
        Assert.Equal(new[] { 1, 2 }, attempts.Select(e => e.Attempt));
        Assert.Empty(await h.Store.ListReplansAsync(failed.Id));
        await h.ReopenAsync();
        await h.Scheduler.RetryAsync(failed.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        var reason = (await h.Store.GetRunAsync(failed.Id))!.FailureReason;
        Assert.Contains("Lifetime replan budget exhausted (1/1)", reason);
        Assert.Contains("Open blockers:", reason);
        Assert.Equal(attempts.Select(e => e.Id),
            (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").Select(e => e.Id));
        Assert.Empty(await h.Store.ListReplansAsync(failed.Id));
    }

    [Theory]
    [InlineData("last-check-failure", "replace", true)]
    [InlineData("no-checks", "replace", true)]
    [InlineData("green", "unsolvable", true)]
    [InlineData("green", "empty", true)]
    [InlineData("green", "empty", false)]
    [InlineData("green", "tampered", true)]
    [InlineData("green", "unchanged", true)]
    public async Task Automatic_replan_retains_only_verified_work_and_cleans_up_without_replacements(string verification, string outcome, bool acceptedTask)
    {
        await using var h = new TaskRecoveryHarness(replanScenario: true, maxReplans: 1, verify: verification != "no-checks");
        if (verification != "no-checks") h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
        if (verification == "last-check-failure") h.Commands.On("check-more", FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1), FakeCommand.Pass());
        var original = h.Runner.Handler!;
        string? prompt = null, head = null;
        var replacements = new List<string>();
        var replacing = false;
        var decisions = 0;
        var checksAtDispatch = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && request.Prompt.Contains("\"solvable\"", StringComparison.Ordinal))
            {
                prompt = request.Prompt;
                head = h.Workspaces.Head;
                decisions++;
                Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                Assert.Equal(acceptedTask, File.Exists(Path.Combine(request.WorkingDirectory, "accepted.txt")));
                replacing = true;
                if (outcome == "tampered") File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), "not what was verified");
                var review = (await h.Store.ListReviewsAsync(1)).Last(r => !r.Approved);
                var ids = new[] { $"R{review.ExecutionId}-B1", $"R{review.ExecutionId}-B2" };
                var split = verification is "green" or "no-checks";
                var json = outcome switch
                {
                    "unchanged" => JsonSerializer.Serialize(new { solvable = true, planChange = "scope", reason = "Retry.", tasks = new[] { new { title = "Renamed", criteria = new[] { "AC1" }, blockerIds = ids }, new { title = "Renamed again", criteria = new[] { "AC1" }, blockerIds = Array.Empty<string>() } } }),
                    "unsolvable" => """{"solvable":false,"reason":"Which deployment is authoritative?"}""",
                    "empty" => """{"solvable":true,"reason":"committed code meets AC1","tasks":[],"met":["AC1"]}""",
                    _ => JsonSerializer.Serialize(new { solvable = true, planChange = "ownership", reason = "Separate implementation and edge-case evidence.", tasks = new[] { new { title = "Replacement", criteria = new[] { "AC1" }, blockerIds = split ? ids[..1] : ids }, new { title = "Later", criteria = split ? new[] { "AC1" } : Array.Empty<string>(), blockerIds = split ? ids[1..] : Array.Empty<string>() } } })
                };
                return new AgentResult(true, null, 1, 1, json);
            }
            if (replacing && request.Role == "implement")
            {
                replacements.Add(request.Prompt);
                if (replacements.Count == 1)
                {
                    var retained = verification == "green";
                    Assert.Equal(retained ? "partial 2\n" : "base\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                    Assert.Equal("accepted\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "accepted.txt")));
                    Assert.Equal(retained, File.Exists(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    if (retained) Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    Assert.Equal(head, h.Workspaces.Head);
                    checksAtDispatch = h.Commands.Requests.Count;
                }
                File.WriteAllText(Path.Combine(request.WorkingDirectory, $"replacement-{replacements.Count}.txt"), "done\n");
                return new AgentResult(true, null, 1, 1, "done");
            }
            if (replacing && request.Role == "review") return new AgentResult(true, null, 1, 1, request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal) ? """{"summary":"accepted","criteria":[{"id":"AC1","met":true,"reason":"proof"}],"findings":[]}""" : """{"summary":"passed","findings":[]}""");
            if (!acceptedTask && request.Role == "investigate") return new AgentResult(true, null, 1, 1, """{"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],"tasks":[{"title":"Partial","criteria":["AC1"]}]}""");
            return await original(call, index, ct);
        };
        var run = await h.FailAsync(outcome == "replace" ? RunState.Succeeded : RunState.Failed);
        Assert.NotNull(prompt);
        if (acceptedTask) Assert.Equal((await h.Store.ListTasksAsync(run.Id)).First(t => t.Number == 1).CommitSha, head);
        if (outcome == "tampered")
        {
            Assert.Equal(1, decisions);
            Assert.Contains("checkpoint is stale", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Empty(replacements);
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            Assert.Equal("not what was verified", File.ReadAllText(Path.Combine(run.WorktreePath!, "seed.txt")));
            Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "partial.txt")));
            Assert.Equal(head, h.Workspaces.Head);
            return;
        }
        if (outcome is "empty" or "unchanged")
        {
            if (outcome == "unchanged") Assert.Contains("unchanged obligations and owners", prompt);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "replan"));
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            Assert.Empty(replacements);
            Assert.True(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            return;
        }
        if (outcome == "unsolvable")
        {
            Assert.Contains("Which deployment is authoritative?", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Equal(head, h.Workspaces.Head);
            Assert.Equal("base\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "seed.txt")));
            Assert.False(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            var workspace = await h.Workspaces.OpenAsync(h.Config.Repos["r"].Path, "main", run.WorktreePath!, run.Branch!, CancellationToken.None);
            Assert.Empty(await h.Workspaces.ChangedFilesAsync(workspace, CancellationToken.None));
            return;
        }
        Assert.Equal(2, replacements.Count);
        Assert.DoesNotContain("<replan_handoff>", replacements[1]);
        if (verification != "no-checks") Assert.True(h.Commands.Requests.Count >= checksAtDispatch + 4);
        foreach (var task in new[] { 4, 5 }) Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task && r.Reviewer is null);
        Assert.DoesNotContain("<replan_handoff>", replacements[0]);
    }
}
