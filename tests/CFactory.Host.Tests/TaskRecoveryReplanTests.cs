using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;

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
        await using var h = new Harness(maxReplans: outcome == "exhausted" ? 0 : 2, maxAttempts: 4) { ReportPlanConflict = true };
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
        var run = await h.FailAsync(outcome switch { "replace" => RunState.Succeeded, "stop" => RunState.NeedsClarification, _ => RunState.Failed });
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
        if (outcome is "exhausted" or "stop")
        {
            if (outcome == "exhausted") Assert.Contains("Operator review needed", run.FailureReason);
            var request = await h.RequestAsync(run);
            var source = request.Source;
            var checkpoint = await h.Store.GetTaskCheckpointAsync(run.Id, source.Plan, source.TaskNumber, source.ExecutionId);
            Assert.NotNull(checkpoint);
            Assert.Equal("blocked-handoff", checkpoint.FailureKind);
            Assert.Equal(gates[1].BlockedCandidateTree, checkpoint.Workspace.Tree);
            h.Runner.Handler = original;
            await h.ReopenAsync();
            if (outcome == "stop")
            {
                await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.ProceedAsync(run.Id));
                await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, "  ", request));
                await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, "reset", request with { Mode = TaskRecoveryMode.Clean }));
            }
            h.OnContinuation = agent =>
            {
                Assert.Equal("blocked 2\n", File.ReadAllText(Path.Combine(agent.WorkingDirectory, "seed.txt")));
                Assert.Contains("The blocked candidate did not pass", agent.Prompt);
                Assert.Contains("operator clarification", agent.Prompt);
                return Task.CompletedTask;
            };
            await h.Scheduler.RetryAsync(run.Id, "operator clarification", request);
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task > 3 && r.Approved);
            Assert.True(h.Commands.Requests.Count > 2);
        }
        if (outcome == "replace")
        {
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task > 3 && r.Approved);
            Assert.True(h.Commands.Requests.Count > 2);
        }
    }

    [Fact]
    public async Task Repeated_criterion_stops_before_fourth_attempt_and_resumes_with_clarification()
    {
        await using var h = new Harness(maxReplans: 1, maxAttempts: 4);
        var original = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (call.Request.Role == "review" && call.Request.Prompt.Contains("<task_repair_claims>"))
            {
                var prior = (await h.Store.ListReviewsAsync(1)).Last(r => r.Task == 2);
                var scenario = new { trigger = "Partial implementation is used", failure = "Required behavior fails" };
                var finding = new { severity = "must", criterion = "AC1", origin = "unresolved", priorBlockerId = $"R{prior.ExecutionId}-B1",
                    unresolved = scenario, criterionEvidence = new { kind = "defect", scenario.trigger, scenario.failure },
                    file = "seed.txt", line = 1, problem = "old blocker", fix = "Prove the missing case" };
                return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { summary = "rejected", findings = new[] { finding } }));
            }
            return await original(call, index, ct);
        };
        var run = await h.FailAsync(RunState.NeedsClarification);
        Assert.Contains("AC1", run.FailureReason);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal(3, (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Task == 2));
        var request = await h.RequestAsync(run);
        h.Runner.Handler = original;
        await h.ReopenAsync();
        h.OnContinuation = agent =>
        {
            Assert.Contains("clarified boundary", agent.Prompt);
            Assert.Equal("partial 3\n", File.ReadAllText(Path.Combine(agent.WorkingDirectory, "seed.txt")));
            return Task.CompletedTask;
        };
        await h.Scheduler.RetryAsync(run.Id, "clarified boundary", request);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task > 3 && r.Approved);
    }

    [Theory]
    [InlineData("check", "verify")]
    [InlineData("check-more", "second-check")]
    public async Task Verification_failure_preserves_the_uncommitted_candidate_for_explicit_resume_without_replan(
        string command, string check)
    {
        await using var h = new Harness(maxReplans: 1);
        h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
        // The accepted task and the first attempt at the partial task pass both checks.
        h.Commands.On(command, FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1));

        var run = await h.FailAsync();

        Assert.StartsWith($"Task 2 of 3 'Partial' did not succeed after 2 attempts: {check} failed with exit code 1.", run.FailureReason);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "investigate" && r.Prompt.Contains("<recovery_evidence>"));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], tasks.Select(t => t.State));
        Assert.Null(tasks[1].CommitSha);
        Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task == 2);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.DoesNotContain(executions, e => e.Stage is "replan" or "replan-blocked-pair");
        var failed = Assert.Single(executions, e => e is { Stage: "implement", Task: 2, Attempt: 2, State: ExecutionState.Failed });
        var checkpoint = await h.Store.GetTaskCheckpointAsync(run.Id, tasks[1].Plan, tasks[1].Number, failed.Id);
        Assert.NotNull(checkpoint);
        Assert.Equal("verification-exhaustion", checkpoint.FailureKind);
        Assert.Equal(tasks[0].CommitSha, checkpoint.Workspace.Head);
        var path = run.WorktreePath!;
        Assert.Equal(tasks[0].CommitSha, Harness.Git(path, "rev-parse", "HEAD"));
        Assert.Equal("accepted\n", File.ReadAllText(Path.Combine(path, "accepted.txt")));
        Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(path, "seed.txt")));
        Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(path, "partial.txt")));
        Assert.False(File.Exists(Path.Combine(path, "following.txt")));

        var request = await h.RequestAsync(run);
        await h.ReopenAsync();
        h.Commands.On(command, FakeCommand.Pass());
        var before = h.Commands.Requests.Count;
        await h.Scheduler.RetryAsync(run.Id, null, request);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Contains(h.Runner.Requests, r => r.Prompt.Contains("<task_recovery>") && r.Prompt.Contains("<verification_diagnostics>"));
        Assert.Contains(h.Commands.Requests.Skip(before), r => r.FileName == command);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task > 3 && r.Approved);
    }

    [Fact]
    public async Task Review_exhaustion_replan_retains_verified_work_and_rechecks_replacements()
    {
        await using var h = new Harness(maxReplans: 1, twoBlockers: true) { ReportPlanConflict = true };
        h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
        var original = h.Runner.Handler!;
        string? replanPrompt = null;
        string? head = null;
        var replacementPrompts = new List<string>();
        var decisions = 0;
        var checksAtDispatch = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && request.Prompt.Contains("\"solvable\"", StringComparison.Ordinal))
            {
                replanPrompt = request.Prompt;
                head = Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD");
                Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                Assert.Equal("accepted\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "accepted.txt")));
                var review = (await h.Store.ListReviewsAsync(1)).Last(r => !r.Approved);
                var ids = new[] { $"R{review.ExecutionId}-B1", $"R{review.ExecutionId}-B2" };
                // The first proposal silently drops the second current blocker. Correction must name it.
                var tasks = ++decisions == 1
                    ? new[] { new { title = "Only one", criteria = new[] { "AC1" }, blockerIds = ids[..1] } }
                    : new[] { new { title = "Replacement", criteria = new[] { "AC1" }, blockerIds = ids[..1] },
                        new { title = "Later", criteria = new[] { "AC1" }, blockerIds = ids[1..] } };
                return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new
                {
                    solvable = true, planChange = "ownership", reason = "Separate implementation and edge-case evidence.", tasks
                }));
            }
            if (decisions > 0 && request.Role == "implement")
            {
                replacementPrompts.Add(request.Prompt);
                if (replacementPrompts.Count == 1)
                {
                    Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                    Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    Assert.Equal(head, Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD"));
                    checksAtDispatch = h.Commands.Requests.Count;
                }
                File.WriteAllText(Path.Combine(request.WorkingDirectory, $"replacement-{replacementPrompts.Count}.txt"), "done\n");
                return new AgentResult(true, null, 1, 1, "done");
            }
            if (decisions > 0 && request.Role == "review")
                return new AgentResult(true, null, 1, 1, request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
                    ? """{"summary":"accepted","criteria":[{"id":"AC1","met":true,"reason":"proof"}],"findings":[]}""" : Pass);
            return await original(call, index, ct);
        };

        var run = await h.FailAsync(RunState.Succeeded);
        Assert.NotNull(replanPrompt);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(tasks[0].CommitSha, head);
        Assert.Equal(2, replacementPrompts.Count);
        Assert.DoesNotContain("<replan_handoff>", replacementPrompts[1]);
        Assert.True(h.Commands.Requests.Count >= checksAtDispatch + 4);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var originalReviews = reviews.Where(r => r.Task == 2 && r.Reviewer is null).OrderBy(r => r.ExecutionId).ToArray();
        Assert.Equal(2, originalReviews.Length);
        foreach (var task in new[] { 4, 5 })
            Assert.Contains(reviews, r => r.Task == task && r.Reviewer is null);
        foreach (var prompt in new[] { replanPrompt, replacementPrompts[0] })
        {
            Assert.Contains("uncommitted work", prompt);
            Assert.Contains("seed.txt", prompt);
            Assert.Contains("partial.txt", prompt);
            Assert.Contains($"R{originalReviews[^1].ExecutionId}-B1", prompt);
            Assert.DoesNotContain("changes were discarded", prompt);
            Assert.DoesNotContain("will not survive that reset", prompt);
        }
        var evidence = replanPrompt.Split("<recovery_evidence>")[1].Split("</recovery_evidence>")[0];
        Assert.DoesNotContain($"R{originalReviews[0].ExecutionId}-B1", evidence);
        Assert.DoesNotContain("advice only", evidence);
        for (var i = 0; i < 2; i++)
        {
            var own = $"R{originalReviews[^1].ExecutionId}-B{i + 1}";
            Assert.Contains(own, replacementPrompts[i]);
            Assert.DoesNotContain($"R{originalReviews[^1].ExecutionId}-B{2 - i}", replacementPrompts[i]);
            Assert.Equal(own, Assert.Single(tasks[3 + i].AssignedBlockers!).Id);
        }
        Assert.Equal(2, decisions);
        Assert.Contains($"unassigned blockers: R{originalReviews[^1].ExecutionId}-B2", replanPrompt);
        Assert.Contains("If you return replacement tasks", replanPrompt);
        Assert.Contains("Plan only the remaining work", replanPrompt);
    }
}
