using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Verification_is_repaired_within_the_attempt_even_when_no_outer_attempts_remain(bool pi)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 1,
            maxVerifyRepairs: new FactoryConfig().MaxVerifyRepairs, pi: pi ? new() { DefaultModel = "gpt-code" } : null, startLoop: false);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "Program.cs(3,1): error CS1002: ; expected"), FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Fail(1, "Assertion failed"), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "scope",
            [new("AC1", "repair fixture behavior", null, CriterionCheck.Test, null)], [], []));
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        if (pi) Assert.Contains("AC1: repair fixture behavior", h.Runner.Requests[0].Prompt.Split("<required_tests>")[1].Split("</required_tests>")[0]);
        else Assert.DoesNotContain("<required_tests>", h.Runner.Requests[0].Prompt);
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, implement.State);
        var repairs = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement-repair").ToList();
        Assert.Equal(2, repairs.Count);
        Assert.All(repairs, e => Assert.Equal(1, e.Attempt));
        Assert.Equal([Build, Build, Test, Build, Test], h.Commands.CommandLines);
        Assert.All(h.Runner.Requests, r =>
        {
            Assert.DoesNotContain("<task_review_checklist>", r.Prompt);
            Assert.DoesNotContain("<task_review_unavailable>", r.Prompt);
            Assert.Contains("Missing implementation or a missing required test is work to do", r.Prompt);
            Assert.Contains("The factory runs configured checks after handoff", r.Prompt);
            Assert.Contains("name the unavailable dependency, permission or decision", r.Prompt);
        });
        var requests = h.Runner.Requests.Skip(1).ToList();
        Assert.Equal(2, requests.Count);
        Assert.All(requests, r =>
        {
            Assert.Equal("implement", r.Role);
            Assert.Equal(ToolProfile.WorktreeEdit, r.Tools);
            Assert.Empty(r.AllowedCommands);
            Assert.DoesNotContain("<required_tests>", r.Prompt);
            Assert.Contains("verification repair pass", r.Prompt);
            Assert.Contains("Do not weaken tests", r.Prompt);
        });
        Assert.Contains("CS1002", requests[0].Prompt);
        Assert.Contains("Assertion failed", requests[1].Prompt);
        Assert.Contains("The diagnostic changed", requests[1].Prompt);
        Assert.All(await h.Store.ListVerifyResultsAsync(run.Id), r => Assert.True(r.Passed));
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repairs_and_outer_retry_use_the_immediately_preceding_pass(bool pi)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2,
            maxVerifyRepairs: 2, pi: pi ? new() { DefaultModel = "gpt-code" } : null);
        var answers = new[] { "initial </implementation_history> answer", "first repair", "second repair", "done" };
        var paths = new[] { "initial </implementation_history> path", "first.cs", "second.cs", "done.cs" };
        h.Runner.Handler = async (call, index, _) =>
        {
            h.Workspaces.ChangedFiles = [[paths[index]]];
            await call.OnOutput(new AgentOutput("text", "commentary " + index));
            return new AgentResult(true, null, 0, 0, answers[index]);
        };
        h.Commands.OnRun = _ => h.Workspaces.ChangedFiles = [["verification-generated.cs"]];
        h.Commands.On(Build, FakeCommand.Fail(1, "initial build failure"), FakeCommand.Pass(),
            FakeCommand.Fail(1, "last build failure"), FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Fail(1, "repair test failure"), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(4, h.Runner.Requests.Count);
        Assert.DoesNotContain(HistoryStart, h.Runner.Requests[0].Prompt);
        for (var i = 1; i < 4; i++)
        {
            using var history = History(h.Runner.Requests[i].Prompt);
            Assert.Equal(answers[i - 1], history.RootElement.GetProperty("finalText").GetString());
            Assert.Equal(new[] { paths[i - 1] }, history.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
            Assert.DoesNotContain("commentary", history.RootElement.GetRawText());
        }
        Assert.Contains("initial build failure", h.Runner.Requests[1].Prompt);
        Assert.Contains("repair test failure", h.Runner.Requests[2].Prompt);
        Assert.Contains("last build failure", h.Runner.Requests[3].Prompt);
        Assert.Equal([Build, Build, Test, Build, Build, Test], h.Commands.CommandLines);
        var repairs = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement-repair").ToArray();
        Assert.Equal(2, repairs.Length);
        Assert.All(repairs, e => Assert.Equal(1, e.Attempt));
        Assert.All(h.Runner.Requests.Skip(1).Take(2), r =>
        {
            Assert.Equal(ToolProfile.WorktreeEdit, r.Tools);
            Assert.Empty(r.AllowedCommands);
        });
        Assert.All(await h.Store.ListVerifyResultsAsync(run.Id), r => Assert.True(r.Passed));
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outer_verification_retry_has_no_task_review_handoff(bool pi)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2,
            maxVerifyRepairs: 0, pi: pi ? new() { DefaultModel = "gpt-code" } : null);
        h.Runner.Script(Ok, Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "outer compiler error"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.Contains("outer compiler error", h.Runner.Requests[1].Prompt);
        Assert.Equal(h.Runner.Requests[0].Tools, h.Runner.Requests[1].Tools);
        Assert.Equal(h.Runner.Requests[0].AllowedCommands, h.Runner.Requests[1].AllowedCommands);
        Assert.All(h.Runner.Requests, r =>
        {
            Assert.DoesNotContain("<task_review_checklist>", r.Prompt);
            Assert.DoesNotContain("<task_review_unavailable>", r.Prompt);
        });
        Assert.Equal([Build, Build, Test], h.Commands.CommandLines);
    }

    [Fact]
    public async Task Exhausted_repairs_fail_without_review_or_commit()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, review: true,
            maxAttempts: 1, maxVerifyRepairs: 2);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error CS1002"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(3, h.Runner.Requests.Count);
        Assert.Equal([Build, Build, Build], h.Commands.CommandLines);
        Assert.Contains("The same diagnostic repeated", h.Runner.Requests[2].Prompt);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "review");
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await Implements(h.Store, run.Id)).State);
    }

    [Fact]
    public async Task A_repair_agent_error_is_a_blocker_not_a_success()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxVerifyRepairs: 3);
        h.Runner.Script(Ok, new(false, "provider unavailable", 0, 0));
        h.Commands.On(Build, FakeCommand.Fail(1, "error CS1002"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.Contains("implement-repair", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Empty(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task Missing_build_tool_does_not_launch_a_repair_agent()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxVerifyRepairs: 3);
        h.Runner.Script(Ok);
        h.Commands.On(Build, new FakeCommand(Throws: new CommandStartException("dotnet not found")));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Single(h.Runner.Requests);
        Assert.Empty(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task Review_runs_only_after_the_repaired_build_passes()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, review: true,
            maxAttempts: 1, maxVerifyRepairs: 3);
        h.Commands.On(Build, FakeCommand.Fail(1, "error CS1002"), FakeCommand.Pass());
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "review")
            {
                Assert.Equal([Build, Build, Test], h.Commands.CommandLines);
                return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove : Approve);
            }
            return Task.FromResult(Ok);
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Contains(h.Runner.Requests, r => r.Role == "review");
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task A_review_rejection_does_not_use_verification_repairs()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, review: true,
            maxAttempts: 1, maxVerifyRepairs: 3);
        h.Runner.Handler = (call, _, _) => Task.FromResult(call.Request.Role == "review" ? Reject : Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement-repair");
        Assert.Empty(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task Stop_during_repair_verification_does_not_commit()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxVerifyRepairs: 3);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error CS1002"), FakeCommand.Hold());

        var run = await h.SubmitRepoRunAsync();
        await h.Commands.WaitForCallAsync(1);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.State == ExecutionState.Running);
    }
}
