using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Repository runs whose repository has verify commands.</summary>
public partial class RunSchedulerTests
{
    private const string Build = "dotnet build --nologo";
    private const string Test = "dotnet test";

    private static readonly VerifyCommand[] BuildAndTest =
    [
        new() { Name = "build", Command = "dotnet", Args = ["build", "--nologo"], TimeoutMinutes = 15 },
        new() { Name = "test", Command = "dotnet", Args = ["test"] },
    ];

    private static async Task<List<(string Kind, string Text)>> OutputOf(InMemoryRunStore store, AgentExecution execution) =>
        [.. (await store.ListOutputAsync(execution.Id)).Select(o => (o.Kind, o.Text))];

    private static async Task<List<AgentExecution>> Implements(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "implement")];

    [Fact]
    public async Task Passing_verify_commands_run_in_order_in_the_worktree_and_the_run_commits()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Pass("Build succeeded."));
        h.Commands.On(Test, FakeCommand.Pass("Passed: 3"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);
        Assert.Equal([Build, Test], h.Commands.CommandLines);
        Assert.All(h.Commands.Requests, r => Assert.Equal(stored.WorktreePath, r.WorkingDirectory));
        Assert.Equal([TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30)], h.Commands.Requests.Select(r => r.Timeout));

        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, implement.State);
        var output = await OutputOf(h.Store, implement);
        Assert.Equal(
        [
            ("system", "rules: none"),
            ("system", "verify build: dotnet build --nologo"),
            ("verify", "Build succeeded."),
            ("system", "verify build: passed in 1:05"),
            ("system", "verify test: dotnet test"),
            ("verify", "Passed: 3"),
            ("system", "verify test: passed in 1:05"),
        ], output.Skip(1).Where(o => o.Kind is "system" or "verify"));
        Assert.Single(output, o => o.Kind == "agent-work-ms" && long.Parse(o.Text) >= 0);
        Assert.Equal(2, output.Count(o => o.Kind == "task-check-ms" && long.Parse(o.Text) >= 0));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
    }

    [Fact]
    public async Task A_failing_build_rejects_the_attempt_and_its_output_reaches_the_next_attempt()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "Program.cs(3,1): error CS1002: ; expected"), FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal([Build, Build, Test], h.Commands.CommandLines);
        var implements = await Implements(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], implements.Select(e => e.State));
        Assert.Equal("build failed with exit code 1.", implements[0].Error);
        Assert.Equal(("system", "verify build: failed with exit code 1 after 1:05"), (await OutputOf(h.Store, implements[0])).Last(o => o.Kind == "system"));

        var (step, feedback) = Assert.Single(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Equal("implement", step);
        Assert.Equal(1, feedback.Attempt);
        Assert.Equal("build", feedback.Source);
        Assert.Equal("exit-code", feedback.Reason);
        Assert.Equal("build failed with exit code 1.", feedback.Summary);
        Assert.Contains("error CS1002: ; expected", feedback.Details);
        Assert.Empty(feedback.ChangedFiles);

        var prompt = h.Runner.Requests[1].Prompt;
        var start = prompt.IndexOf("<previous_attempts>", StringComparison.Ordinal);
        var end = prompt.IndexOf("</previous_attempts>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        Assert.Contains("error CS1002: ; expected", prompt[start..end]);

        Assert.Equal(h.Workspaces.CommitSha, (await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }

    [Fact]
    public async Task Only_the_last_passing_attempts_verify_results_are_stored()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"), FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Pass());

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var results = await h.Store.ListVerifyResultsAsync(run.Id);
        Assert.Equal(
        [
            new VerifyResult("build", true, 0, TimeSpan.FromSeconds(65)),
            new VerifyResult("test", true, 0, TimeSpan.FromSeconds(65)),
        ], results);
    }

    [Fact]
    public async Task A_rejected_attempt_of_a_later_task_does_not_replace_the_results_of_the_earlier_task()
    {
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 1);
        Answer(h, Investigation("First", "Second"));
        h.Workspaces.ChangedFiles = [["a"], ["a"], ["b", "a"], ["b", "a"]];
        h.Commands.On(Build, FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Pass(), FakeCommand.Fail(1, "boom"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(["build", "test"], (await h.Store.ListVerifyResultsAsync(run.Id)).Select(r => r.Name));
        Assert.All(await h.Store.ListVerifyResultsAsync(run.Id), r => Assert.True(r.Passed));
    }

    [Fact]
    public async Task Verify_does_not_run_when_the_agent_changed_nothing()
    {
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2);
        h.Runner.Script(Ok);
        h.Workspaces.ChangedFiles = [[]];

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Empty(h.Commands.Requests);
        Assert.Equal("no-changes", Assert.Single(await h.Store.ListFeedbackAsync(run.Id)).Feedback.Reason);
    }

    [Fact]
    public async Task A_verify_timeout_gives_timeout_feedback()
    {
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 1);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Timeout("still compiling"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var (_, feedback) = Assert.Single(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Equal("build", feedback.Source);
        Assert.Equal("timeout", feedback.Reason);
        Assert.Equal("build did not finish within 15 minutes.", feedback.Summary);
        Assert.Contains("still compiling", feedback.Details);
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        var log = await OutputOf(h.Store, implement);
        Assert.Contains(("system", "verify build: timed out after 15 min"), log);
        Assert.Contains("recovery: verification failure; decision trigger: None", log[^1].Text);
        Assert.Equal([Build], h.Commands.CommandLines);
    }

    [Fact]
    public async Task Verify_failing_every_attempt_fails_the_run_without_a_commit()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Step 'implement' did not succeed after 3 attempts: build failed with exit code 1.", stored.FailureReason);
        Assert.Null(stored.CommitSha);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.Equal([Build, Build, Build], h.Commands.CommandLines);
        Assert.Equal(3, (await h.Store.ListFeedbackAsync(run.Id)).Count);
    }

    [Fact]
    public async Task A_command_that_cannot_start_fails_the_run_without_retry()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, new FakeCommand(Throws: new CommandStartException("'dotnet' could not be started: not found")));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Step 'implement' failed: verify 'build': 'dotnet' could not be started: not found", stored.FailureReason);
        Assert.Contains("verify 'build'", stored.FailureReason);
        Assert.Contains("could not be started", stored.FailureReason);
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(ExecutionState.Failed, implement.State);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Single(h.Runner.Calls);
        Assert.Null(stored.CommitSha);
    }

    [Fact]
    public async Task Stop_while_a_verify_command_runs_ends_stopped()
    {
        await using var h = new Harness(verify: BuildAndTest);
        h.Runner.Script(Ok);
        h.Commands.On(Build, FakeCommand.Hold());

        var run = await h.SubmitRepoRunAsync();
        await h.Commands.WaitForCallAsync(0);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Null(stored.CommitSha);
        Assert.True(h.Commands.SawCancellation);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.DoesNotContain(executions, e => e.State == ExecutionState.Running);
        Assert.Equal(ExecutionState.Stopped, executions.Last().State);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
    }
}
