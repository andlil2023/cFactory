using CFactory.Core;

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
        // Fresh runs start from origin/main, so publish the evidence before submitting the run.
        Harness.Git(h.Repo, "push", "--quiet", "origin", "refs/heads/main:refs/heads/main");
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
}
