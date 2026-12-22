using System.Text.Json;
using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public sealed class TaskRecoveryAlreadySatisfiedTests
{
    private const string Pass = """{"summary":"fresh review passed","findings":[]}""";

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task Already_satisfied_task_is_independently_reviewed_without_empty_commit(bool proactive, bool validReview, bool inconclusiveProbe)
    {
        // Assert what is journaled when the runner returns, not whether CI can schedule a
        // SQLite write within the production best-effort budget. Run-state waits stay on real time.
        await using var h = new TaskRecoveryHarness { PolicyWriteClock = new FakeTimeProvider() };
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        Directory.CreateDirectory(Path.Combine(h.Root, "rules"));
        File.WriteAllText(Path.Combine(h.Root, "rules", "planning.md"), "---\nkind: review\nroles: [investigate, replan]\n---\nplanning-only-marker\n");
        File.WriteAllText(Path.Combine(h.Root, "rules", "review.md"), "---\nkind: review\nrepos: [r]\npaths: [unmatched/**]\n---\nreview-path-marker\n");
        var owner = proactive ? "First" : "unknown";
        var claim = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"the behavior exists","verification":"configured check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""";
        var approved = """{"independentlyVerified":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"independent inspection","verification":"configured check passed","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""";
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = JsonSerializer.Serialize(new
            {
                summary = "overlap",
                criteria = new[] { new { id = "AC1", text = "Behavior works", check = "test",
                    verification = new { risk = "boundary", existingEvidence = "unknown", gaps = "missing", level = "integration", ownership = owner } } },
                gaps = Array.Empty<object>(),
                tasks = new[] { new { title = "First", description = "Implement behavior", criteria = new[] { "AC1" } },
                    new { title = "Second", description = "Ensure behavior", criteria = new[] { "AC1" } } },
            });
            else if (request.Role == "implement")
            {
                var taskBlock = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (taskBlock.Contains("\"title\": \"First\""))
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior exists\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "existing.test"), "test behavior\n");
                }
                else
                {
                    Assert.Contains("\"alreadySatisfied\"", request.Prompt);
                    answer = claim;
                }
            }
            else if (request.Role == "review")
            {
                if (request.Prompt.StartsWith("Inspect the current committed repository", StringComparison.Ordinal)) answer = inconclusiveProbe ? "Not enough evidence." : claim;
                else if (request.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal))
                {
                    Assert.DoesNotContain("planning-only-marker", request.Prompt);
                    Assert.Contains("review-path-marker", request.Prompt);
                    var source = Path.Combine(request.WorkingDirectory, "evidence.txt");
                    var test = Path.Combine(request.WorkingDirectory, "existing.test");
                    var observed = File.Exists(source) && File.ReadAllText(source) == "behavior exists\n" &&
                        File.Exists(test) && File.ReadAllText(test) == "test behavior\n";
                    answer = validReview && observed ? approved : "{\"independentlyVerified\":false}";
                }
                else if (request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                    answer = """{"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"reviewed"}],"findings":[]}""";
                else answer = Pass;
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(validReview ? RunState.Succeeded : RunState.Failed, "Implement and verify behavior.");
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Done, tasks[0].State);
        var second = tasks[1];
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var receipts = (await h.Store.ListRequestPoliciesAsync(run.Id)).ToDictionary(r => r.ExecutionId);
        var snapshot = await h.Store.GetRuleSnapshotAsync(run.Id);
        Assert.NotNull(snapshot);
        var reviewDefinition = Assert.Single(snapshot.Inventory, r => r.Id == "review");
        var independent = Assert.Single(executions, e => e.Stage == "already-satisfied-review");
        Assert.Equal(("review", second.Number, 1), (independent.Role, independent.Task!.Value, independent.Attempt));
        var reviewRequest = Assert.Single(h.Runner.Requests, r => r.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal));
        Assert.Equal((independent.Role, independent.Model, ToolProfile.WorktreeRead), (reviewRequest.Role, reviewRequest.Model, reviewRequest.Tools));
        Assert.NotNull(reviewRequest.ReadTestResults);
        Assert.Empty(reviewRequest.AllowedCommands);
        Assert.Contains(RulePrompt.Block([snapshot.Definitions.Rules[reviewDefinition.Position]]), reviewRequest.Prompt);
        var independentReceipt = receipts[independent.Id];
        Assert.True(independentReceipt.Prepared);
        Assert.Equal(snapshot.Revision, independentReceipt.PolicyRevision);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, independentReceipt.Dispatch);
        Assert.Equal(new RequestRuleReference(reviewDefinition.Position, reviewDefinition.Revision), Assert.Single(independentReceipt.IncludedRules!));

        if (proactive)
        {
            var probe = Assert.Single(executions, e => e.Stage == "already-satisfied-probe");
            Assert.Equal(("review", second.Number, 1), (probe.Role, probe.Task!.Value, probe.Attempt));
            var probeRequest = Assert.Single(h.Runner.Requests, r => r.Prompt.StartsWith("Inspect the current committed repository", StringComparison.Ordinal));
            Assert.Equal((probe.Role, probe.Model, ToolProfile.WorktreeRead), (probeRequest.Role, probeRequest.Model, probeRequest.Tools));
            Assert.DoesNotContain("<rules>", probeRequest.Prompt);
            var probeReceipt = receipts[probe.Id];
            Assert.True(probeReceipt.Prepared);
            Assert.Equal(snapshot.Revision, probeReceipt.PolicyRevision);
            Assert.Equal(RequestDispatchEvidence.RunnerReturned, probeReceipt.Dispatch);
            Assert.Empty(probeReceipt.IncludedRules!);
        }
        else
        {
            Assert.DoesNotContain(executions, e => e.Stage == "already-satisfied-probe");
        }

        var factoryExecutions = executions.Where(e => e.Role == "factory").ToArray();
        Assert.Contains(factoryExecutions, e => e.Stage == "commit");
        Assert.All(factoryExecutions, e => Assert.False(receipts.ContainsKey(e.Id)));
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "factory");

        if (validReview)
        {
            Assert.Equal(TaskState.Done, second.State);
            Assert.Null(second.CommitSha);
            Assert.NotNull(second.AlreadySatisfied);
            Assert.Equal(independent.Id, second.AlreadySatisfied!.ReviewExecutionId);
            Assert.Equal("evidence.txt", Assert.Single(second.AlreadySatisfied.IndependentEvidence).File);
            Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
            Assert.Contains(factoryExecutions, e => e.Stage == "final-verification");
            var reviews = await h.Store.ListReviewsAsync(run.Id);
            Assert.Contains(reviews, r => r.Task is null && r.Approved);
            Assert.Contains(reviews, r => r.Task == second.Number && r.Approved && r.ExecutionId > independent.Id &&
                executions.Any(e => e.Id == r.ExecutionId && e.Stage == "review"));
            var impls = executions.Where(e => e.Stage == "implement" && e.Task == second.Number).ToArray();
            Assert.Equal(proactive && !inconclusiveProbe ? 0 : 1, impls.Length);
        }
        else
        {
            Assert.Equal(TaskState.Failed, second.State);
            Assert.Null(second.AlreadySatisfied);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        Assert.Equal(tasks[0].CommitSha, Assert.Single(h.Workspaces.Commits).Sha);
        await h.ReopenAsync();
        var reread = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(second.AlreadySatisfied?.Candidate, reread.AlreadySatisfied?.Candidate);
        Assert.Equal(second.State, reread.State);
        if (!validReview)
        {
            Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
            h.Start();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            Assert.Null((await h.Store.ListTasksAsync(run.Id))[1].AlreadySatisfied);
            Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "already-satisfied-review"));
            Assert.Single(h.Workspaces.Commits);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clean_claim_with_tool_or_provider_failure_never_completes_the_task(bool providerFailure)
    {
        await using var h = new TaskRecoveryHarness();
        h.Runner.Handler = async (call, _, _) =>
        {
            var request = call.Request;
            if (request.Role == "investigate") return new AgentResult(true, null, 1, 1, """
                {"summary":"overlap","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"First","criteria":["AC1"]},{"title":"Second","criteria":["AC1"]}]}
                """);
            if (request.Role == "implement")
            {
                var task = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (task.Contains("\"title\": \"First\""))
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "existing.test"), "test behavior\n");
                    return new AgentResult(true, null, 1, 1, "done");
                }
                if (!providerFailure) await call.OnOutput(new AgentOutput("error", "Tool error: read failed"));
                return new AgentResult(!providerFailure, providerFailure ? "provider interrupted" : null, 1, 1,
                    """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""");
            }
            return new AgentResult(true, null, 1, 1, Pass);
        };
        var run = await h.FailAsync(RunState.Failed);
        var second = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, second.State);
        Assert.Null(second.AlreadySatisfied);
        var failedImplementation = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement" && e.Task == second.Number);
        if (providerFailure) Assert.Contains("provider interrupted", failedImplementation.Error);
        else
        {
            Assert.Contains("tool or provider error", failedImplementation.Error);
            var feedback = Assert.Single(await h.Store.ListFeedbackAsync(run.Id, "implement", second.Number)).Feedback;
            Assert.Equal("tool-failure", feedback.Reason);
            Assert.Contains("Tool error: read failed", feedback.Details);
        }
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal((await h.Store.ListTasksAsync(run.Id))[0].CommitSha, Assert.Single(h.Workspaces.Commits).Sha);
    }

    [Fact]
    public async Task A_no_change_claim_cannot_dismiss_an_open_task_review_blocker()
    {
        await using var h = new TaskRecoveryHarness();
        var secondImplementations = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = """
                {"summary":"overlap","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"First","criteria":["AC1"]},{"title":"Second","criteria":["AC1"]}]}
                """;
            else if (request.Role == "implement")
            {
                var task = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (task.Contains("\"title\": \"First\""))
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "existing.test"), "test behavior\n");
                }
                else if (++secondImplementations == 1) File.WriteAllText(Path.Combine(request.WorkingDirectory, "unfinished.txt"), "unfinished\n");
                else answer = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""";
            }
            else if (request.Role == "review")
                answer = secondImplementations == 0 ? Pass : """{"summary":"unresolved","findings":[{"severity":"must","criterion":"AC1","criterionEvidence":{"kind":"defect","trigger":"The unfinished behavior is used","failure":"The required behavior is incomplete"},"file":"unfinished.txt","line":1,"problem":"Required behavior is incomplete"}]}""";
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(RunState.Failed);
        var task = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, task.State);
        Assert.Null(task.AlreadySatisfied);
        Assert.Equal(2, secondImplementations);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal((await h.Store.ListTasksAsync(run.Id))[0].CommitSha, Assert.Single(h.Workspaces.Commits).Sha);
        await h.ReopenAsync();
        var retryClaims = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") retryClaims++;
            return Task.FromResult(new AgentResult(true, null, 1, 1,
                """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}"""));
        };
        await h.Scheduler.RetryAsync(run.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.True(retryClaims > 0);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.DoesNotContain(await h.Store.ListTasksAsync(run.Id), t => t.AlreadySatisfied is not null);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
        Assert.Single(h.Workspaces.Commits);
    }
}
