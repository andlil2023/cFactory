using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host.Tests;

public sealed class TaskReviewHandoffRestartTests
{
    [Fact]
    public async Task Reopening_a_limited_stall_decision_never_redispatches_the_stalled_edit()
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false, investigate: false, maxAttempts: 5, maxReplans: 1);
        h.Workspaces.Snapshots = ["A", "B", "C", "D", "E"];
        var plannerCalls = 0;
        static AgentResult Answer(string json) => new(true, null, 0, 0, json);
        h.Runner.Handler = async (call, _, _) =>
        {
            var request = call.Request;
            if (request.Role == "investigate")
            {
                Assert.Contains("Do not retry the same strategy", request.Prompt);
                return ++plannerCalls == 1 ? new(false, "usage limited", 0, 0, null, true)
                    : Answer("""{"solvable":false,"reason":"Need operator decision"}""");
            }
            var prior = (await h.Store.ListReviewsAsync(1)).LastOrDefault();
            var id = $"R{prior?.ExecutionId}-B1";
            if (request.Role == "implement") return prior is null ? Answer("initial") : Answer(JsonSerializer.Serialize(new
            {
                dispositions = new[] { new { id, status = "addressed", change = "Changed delay", reference = "retry.json" } }
            }));
            var scenario = new { trigger = "request times out", failure = "no retry" };
            var planConflict = new { task = 1, owner = (int?)null, prerequisite = "Retry persistence contract",
                whyBefore = "The policy cannot retry timed-out requests safely until the storage layer tracks their identity." };
            object finding = prior is null ? new { severity = "must", problem = "policy", origin = "regression", regression = scenario, planConflict }
                : new { severity = "must", problem = "policy", origin = "unresolved", priorBlockerId = id, unresolved = scenario, planConflict };
            return Answer(JsonSerializer.Serialize(new { findings = new[] { finding } }));
        };
        var run = await h.ExecuteAsync(RunState.Paused);
        await h.ReopenAsync();
        var saved = (await h.Store.ListFeedbackAsync(run.Id)).Last().Feedback.Stall;
        Assert.NotNull(saved);
        Assert.Contains("Changed delay", saved.LastStrategy);
        Assert.Equal("no retry", (await h.Store.ListReviewsAsync(run.Id)).Last().Findings.Single().Recheck?.Failure);
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(3, executions.Count(e => e.Stage == "implement"));
        Assert.Equal(3, executions.Count(e => e.Stage == "review"));
        Assert.Equal(2, plannerCalls);
        var budget = ReplanBudget.Read(executions, await h.Store.ListReplansAsync(run.Id), 1, 1);
        Assert.Equal(1, budget.Consumed);
        Assert.False(budget.Available);
    }

    // Real SQLite and a file-backed retry policy; model, workspace provider and verify command are fixtures.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopen_preserves_the_checklist_and_does_not_grant_another_correction(bool malformedOnResume)
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false, investigate: false, maxAttempts: 2, maxReplans: 0);
        h.Workspaces.ChangedFiles = [["retry.json"]];
        var resumed = false;
        static AgentResult Answer(string json) => new(true, null, 0, 0, json);
        static JsonElement Block(string prompt, string name) => JsonSerializer.Deserialize<JsonElement>(
            prompt.Split($"<{name}>")[1].Split($"</{name}>")[0]);

        h.Runner.Handler = async (call, _, ct) =>
        {
            var r = call.Request;
            var path = Path.Combine(r.WorkingDirectory, "retry.json");
            if (r.Role == "review")
            {
                // Judge what the policy actually says, not whether the implementer filled in the checklist.
                var policy = JsonSerializer.Deserialize<JsonElement>(await File.ReadAllTextAsync(path, ct));
                if (!resumed && policy.GetProperty("delayMs").GetInt32() == 100)
                    return new AgentResult(false, "usage limited during review", 0, 0, null, true);
                var findings = new List<object>();
                var scenario = new { trigger = "First request times out", failure = "No retry is scheduled" };
                if (policy.GetProperty("retries").GetInt32() == 0)
                {
                    if (!resumed) findings.Add(new { severity = "must", problem = "Retries disabled", origin = "regression", regression = scenario });
                    else
                    {
                        var claims = Block(r.Prompt, "task_repair_claims");
                        var priorId = claims.GetProperty("blockers")[0].GetProperty("id").GetString();
                        Assert.Equal(priorId, claims.GetProperty("dispositions")[0].GetProperty("id").GetString());
                        Assert.Equal("disputed", claims.GetProperty("dispositions")[0].GetProperty("status").GetString());
                        Assert.True(claims.GetProperty("factoryVerification")[0].GetProperty("passed").GetBoolean());
                        findings.Add(new { severity = "must", problem = "Retries still disabled", origin = "unresolved", priorBlockerId = priorId, unresolved = scenario });
                    }
                }
                if (policy.GetProperty("delayMs").GetInt32() < 0)
                    findings.Add(new { severity = "must", problem = "Invalid delay", origin = "regression",
                        regression = new { trigger = "Schedule a retry", failure = "Delay is negative" } });
                return Answer(JsonSerializer.Serialize(new { findings }));
            }
            Assert.Equal("implement", r.Role);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(r.WorkingDirectory);
                await File.WriteAllTextAsync(path, """{"retries":0,"delayMs":-2}""", ct);
                return Answer("Added retry policy");
            }
            var items = Block(r.Prompt, "task_review_checklist");
            var a = items[0].GetProperty("id").GetString();
            var b = items[1].GetProperty("id").GetString();
            var repairedDelay = new { id = b, status = "addressed", change = "Set a nonnegative delay", reference = "retry.json:delayMs" };
            if (r.Tools == ToolProfile.WorktreeRead)
            {
                Assert.False(resumed);
                Assert.Equal(b, Block(r.Prompt, "prior_response").GetProperty("validEntries")[0].GetProperty("id").GetString());
                return malformedOnResume ? new AgentResult(false, "usage limited", 0, 0, null, true)
                    : Answer(JsonSerializer.Serialize(new { dispositions = new object[]
                        { new { id = a, status = "disputed", justification = "Retries enabled by default" }, repairedDelay } }));
            }
            Assert.False(resumed, "A completed write must not be replayed after reopening.");
            await File.WriteAllTextAsync(path, """{"retries":0,"delayMs":100}""", ct);
            return Answer(JsonSerializer.Serialize(new { dispositions = new[] { repairedDelay } }));
        };

        var run = await h.ExecuteAsync(RunState.Paused);
        var before = (await h.Store.ListFeedbackAsync(run.Id)).Select(row => row.Feedback.ToJson()).ToArray();
        await h.ReopenAsync();
        resumed = true;
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var feedback = (await h.Store.ListFeedbackAsync(run.Id)).Select(row => row.Feedback).ToArray();
        Assert.Equal(before, feedback.Take(before.Length).Select(f => f.ToJson()));
        Assert.Equal(malformedOnResume ? "handoff-correction-exhausted" : "review-rejected", feedback[^1].Reason);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(malformedOnResume ? ExecutionState.Limited : ExecutionState.Succeeded,
            Assert.Single(executions, e => e.Stage == "handoff-correction").State);
        Assert.Equal(2, h.Runner.Requests.Count(r => r.Role == "implement" && r.Tools is ToolProfile.WorktreeEdit or ToolProfile.WorktreeEditVerify));
        Assert.Equal([1, 2, 2], executions.Where(e => e.Stage == "implement").Select(e => e.Attempt));
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        Assert.Equal(malformedOnResume ? 1 : 2, reviews.Count);
        Assert.False(reviews[^1].Approved);
        if (!malformedOnResume) Assert.Equal("unresolved", Assert.Single(reviews[^1].Findings).Origin);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);

        var repair = h.Runner.Requests.Last(r => r.Role == "implement");
        var history = Block(repair.Prompt, "previous_attempts");
        Assert.Equal("verify", history[0].GetProperty("factoryVerification")[0].GetProperty("name").GetString());
        Assert.Equal(0, history[0].GetProperty("factoryVerification")[0].GetProperty("exitCode").GetInt32());
        Assert.Equal("handoff-correction-requested", history[1].GetProperty("reason").GetString());
        var checklist = Block(repair.Prompt, "task_review_checklist");
        Assert.Equal(2, checklist.GetArrayLength());
        Assert.Equal($"R{reviews[0].ExecutionId}-B1", checklist[0].GetProperty("id").GetString());
        Assert.Contains("No retry is scheduled", checklist[0].GetProperty("finding").GetProperty("problem").GetString());
        Assert.Equal($"R{reviews[0].ExecutionId}-B2", checklist[1].GetProperty("id").GetString());
    }
}
