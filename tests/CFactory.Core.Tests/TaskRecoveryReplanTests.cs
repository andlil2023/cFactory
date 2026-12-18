using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryReplanTests
{
    [Fact]
    public void Recurrence_requires_three_current_ordinary_verdicts_and_grounded_unresolved_findings()
    {
        var finding = new ReviewFinding(RuleSeverity.Must, null, "src/File.cs", 1, "problem", null, "AC3", "unresolved")
            { Grounding = "criterion" };
        Review Verdict(int attempt, ReviewFinding f) => new(attempt, attempt, false, "reject", [], [f], Task: 7);
        var first = Verdict(1, finding with { Origin = null });
        var last = Verdict(3, finding);
        string? Detect(Review middle) => TaskRecoveryDecision.RecurringCriterion(7, 3, [first, middle, last]);
        var prior = Verdict(2, finding);
        Assert.Equal("AC3", Detect(prior));
        Assert.Null(Detect(prior with { Task = 8 }));
        Assert.Null(Detect(prior with { Round = 1 }));
        Assert.Null(Detect(prior with { Approved = true }));
        Assert.Null(Detect(prior with { Attempt = 1 }));
        Assert.Null(Detect(Verdict(2, finding with { Origin = "unknown", History = "repeat" })));
        Assert.Null(Detect(Verdict(2, finding with { File = "another.cs" })));
        Assert.Null(Detect(Verdict(2, finding with { Criterion = "AC4" })));
        Assert.Null(Detect(Verdict(2, finding with { Severity = RuleSeverity.Should })));
        Assert.Null(Detect(Verdict(2, finding with { Grounding = "rule" })));
        Assert.Null(TaskRecoveryDecision.RecurringCriterion(7, 2, [first, prior, last]));
    }

    [Fact]
    public async Task Replacement_limit_survives_database_reopen_and_retry_on_the_same_run()
    {
        await using var h = new TaskRecoveryHarness(replanScenario: true, maxReplans: 4, maxReplacedTasksPerRun: 2);
        var failed = await h.FailAsync(); // Two unreadable planner answers, no accepted replan or replaced rows.
        var previous = (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").Select(e => e.Id).ToArray();
        Assert.Equal(2, previous.Length);
        await h.ReopenAsync();
        await h.Scheduler.RetryAsync(failed.Id, null); // Replaces the failed and pending tasks; reaches 2 exactly.
        await h.ReopenAsync();
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Contains("maxReplacedTasksPerRun 2", (await h.Store.GetRunAsync(failed.Id))!.FailureReason);
        Assert.Equal(previous, (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").Select(e => e.Id));
        Assert.Equal(2, (await h.Store.ListTasksAsync(failed.Id)).Count(t => t.State == TaskState.Replaced));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(TaskRecoveryMode.Clean)]
    [InlineData(TaskRecoveryMode.Resume)]
    public async Task Crossing_replacement_limit_refuses_retry_before_reset_or_task_changes(TaskRecoveryMode? mode)
    {
        await using var h = new TaskRecoveryHarness(maxReplacedTasksPerRun: 1);
        var failed = await h.FailAsync();
        var source = await h.RequestAsync(failed);
        await h.ReopenAsync();
        var before = (await h.Store.ListTasksAsync(failed.Id)).Select(t => (t.Number, t.State)).ToArray();
        var path = Path.Combine(failed.WorktreePath!, "seed.txt");
        Assert.Equal("partial 2\n", File.ReadAllText(path));
        var refusal = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null,
            mode is null ? null : source with { Mode = mode.Value }));
        Assert.Contains("maxReplacedTasksPerRun 1", refusal.Message);
        Assert.Equal(before, (await h.Store.ListTasksAsync(failed.Id)).Select(t => (t.Number, t.State)));
        Assert.Equal("partial 2\n", File.ReadAllText(path));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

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
    [InlineData("no-checks", "replace", true)]
    [InlineData("green", "unsolvable", true)]
    [InlineData("green", "empty", true)]
    [InlineData("green", "empty", false)]
    [InlineData("green", "tampered", true)]
    [InlineData("green", "unchanged", true)]
    public async Task Automatic_replan_retains_verified_work_for_clarification_or_replacements(string verification, string outcome, bool acceptedTask)
    {
        await using var h = new TaskRecoveryHarness(replanScenario: true, maxReplans: 1, verify: verification != "no-checks");
        if (verification != "no-checks") h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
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
                var json = outcome switch
                {
                    "unchanged" => JsonSerializer.Serialize(new { solvable = true, planChange = "scope", reason = "Retry.", tasks = new[] { new { title = "Renamed", criteria = new[] { "AC1" }, blockerIds = ids }, new { title = "Renamed again", criteria = new[] { "AC1" }, blockerIds = Array.Empty<string>() } } }),
                    "unsolvable" => """{"solvable":false,"reason":"Which deployment is authoritative?"}""",
                    "empty" => """{"solvable":true,"reason":"committed code meets AC1","tasks":[],"met":["AC1"]}""",
                    _ => JsonSerializer.Serialize(new { solvable = true, planChange = "ownership", reason = "Separate implementation and edge-case evidence.", tasks = new[] { new { title = "Replacement", criteria = new[] { "AC1" }, blockerIds = ids[..1] }, new { title = "Later", criteria = new[] { "AC1" }, blockerIds = ids[1..] } } })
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
        var run = await h.FailAsync(outcome switch { "replace" => RunState.Succeeded, "unsolvable" => RunState.NeedsClarification, _ => RunState.Failed });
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
            if (outcome == "unchanged")
            {
                Assert.Contains("unchanged obligations and owners", prompt);
                Assert.Contains("unchanged obligations and owners", run.FailureReason);
                Assert.All((await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "replan"),
                    e => Assert.Contains("unchanged obligations and owners", e.Error));
            }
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
            Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "seed.txt")));
            Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "partial.txt")));
            var source = (await h.RequestAsync(run)).Source;
            Assert.NotNull(await h.Store.GetTaskCheckpointAsync(run.Id, source.Plan, source.TaskNumber, source.ExecutionId));
            return;
        }
        Assert.Equal(2, replacements.Count);
        Assert.DoesNotContain("<replan_handoff>", replacements[1]);
        if (verification != "no-checks") Assert.True(h.Commands.Requests.Count >= checksAtDispatch + 4);
        foreach (var task in new[] { 4, 5 }) Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task && r.Reviewer is null);
        Assert.DoesNotContain("<replan_handoff>", replacements[0]);
    }
}
