using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryAlreadySatisfiedTests : TaskRecoveryTestBase
{
    [Fact]
    public async Task Already_satisfied_first_task_uses_the_base_candidate_and_runs_the_final_gate()
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        File.WriteAllText(Path.Combine(h.Repo, "evidence.txt"), "already present\n");
        File.WriteAllText(Path.Combine(h.Repo, "existing.test"), "test behavior\n");
        Harness.Git(h.Repo, "add", "evidence.txt", "existing.test");
        Harness.Git(h.Repo, "commit", "--quiet", "-m", "existing behavior");
        var baseline = Harness.Git(h.Repo, "rev-parse", "HEAD");
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            var answer = request.Role == "investigate" ? """
                {"summary":"already done","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"Only","criteria":["AC1"]}]}
                """ : request.Role == "implement" ? """
                {"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"configured check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}
                """ : request.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal) ? """
                {"independentlyVerified":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"inspected","verification":"configured check passed","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}
                """ : request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal) ?
                """{"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"inspected"}],"findings":[]}""" : Pass;
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(RunState.Succeeded);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Null(task.CommitSha);
        Assert.Equal(baseline, task.AlreadySatisfied!.Candidate);
        Assert.Equal(baseline, (await h.Store.GetRunAsync(run.Id))!.CommitSha);
        Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
        Assert.Equal("0", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task Already_satisfied_task_is_independently_reviewed_without_empty_commit(bool proactive, bool validReview, bool inconclusiveProbe)
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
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
                else answer = claim;
            }
            else if (request.Role == "review")
            {
                if (request.Prompt.StartsWith("Inspect the current committed repository", StringComparison.Ordinal)) answer = inconclusiveProbe ? "Not enough evidence." : claim;
                else if (request.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal))
                {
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
        if (validReview)
        {
            Assert.Equal(TaskState.Done, second.State);
            Assert.Null(second.CommitSha);
            Assert.NotNull(second.AlreadySatisfied);
            Assert.Equal("evidence.txt", Assert.Single(second.AlreadySatisfied!.IndependentEvidence).File);
            Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null && r.Approved);
            var commits = Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}");
            Assert.Equal("1", commits);
            var impls = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement" && e.Task == second.Number).ToArray();
            Assert.Equal(proactive && !inconclusiveProbe ? 0 : 1, impls.Length);
        }
        else
        {
            Assert.Equal(TaskState.Failed, second.State);
            Assert.Null(second.AlreadySatisfied);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        await h.ReopenAsync(start: false);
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
            Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clean_claim_with_tool_or_provider_failure_never_completes_the_task(bool providerFailure)
    {
        await using var h = new Harness();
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
                    return new AgentResult(true, null, 1, 1, "done");
                }
                if (!providerFailure) await call.OnOutput(new AgentOutput("error", "Tool error: read failed"));
                return new AgentResult(!providerFailure, providerFailure ? "provider interrupted" : null, 1, 1,
                    """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}""");
            }
            return new AgentResult(true, null, 1, 1, Pass);
        };
        var run = await h.FailAsync(RunState.Failed);
        var second = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, second.State);
        Assert.Null(second.AlreadySatisfied);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
    }

    [Fact]
    public async Task A_no_change_claim_cannot_dismiss_an_open_task_review_blocker()
    {
        await using var h = new Harness();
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
                if (task.Contains("\"title\": \"First\"")) File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior\n");
                else if (++secondImplementations == 1) File.WriteAllText(Path.Combine(request.WorkingDirectory, "unfinished.txt"), "unfinished\n");
                else answer = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}""";
            }
            else if (request.Role == "review")
                answer = secondImplementations == 0 ? Pass : """{"summary":"unresolved","findings":[{"severity":"must","criterion":"AC1","file":"unfinished.txt","line":1,"problem":"Required behavior is incomplete"}]}""";
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(RunState.Failed);
        var task = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, task.State);
        Assert.Null(task.AlreadySatisfied);
        Assert.Equal(2, secondImplementations);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
        await h.ReopenAsync(start: false);
        h.Runner.Handler = (_, _, _) => Task.FromResult(new AgentResult(true, null, 1, 1,
            """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}"""));
        await h.Scheduler.RetryAsync(run.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.DoesNotContain(await h.Store.ListTasksAsync(run.Id), t => t.AlreadySatisfied is not null);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
    }
}
