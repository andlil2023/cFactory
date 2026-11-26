using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Retry of a Failed or Stopped repository run: refusals, worktree reset, queueing and the log line.</summary>
public partial class RunSchedulerTests
{
    private const string RetryWorktree = "/work/run-1";

    /// <summary>A run that ended in <paramref name="state"/> with a worktree, a specification and the given task states.</summary>
    private static async Task<Run> SeedEndedRunAsync(Harness h, RunState state, string? reason, params TaskState[] tasks)
    {
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", RetryWorktree);
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)], [], []));
        if (tasks.Length > 0)
        {
            await h.Store.AddTasksAsync(run.Id, 1, [.. tasks.Select((_, i) => new TaskDraft($"Task {i + 1}", "Do it.", ["AC1"], []))]);
            for (var i = 0; i < tasks.Length; i++)
                if (tasks[i] == TaskState.Done) await h.Store.SetTaskDoneAsync(run.Id, i + 1, FirstSha, ["a.cs"]);
        }
        return await h.Store.SetRunStateAsync(run.Id, state, reason);
    }

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    public async Task Retry_queues_a_failed_or_stopped_run_and_clears_the_reason(RunState state)
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, state, state == RunState.Failed ? "verify failed" : null, TaskState.Done);

        var queued = await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal(RunState.Queued, queued!.State);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Queued, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.Equal(run.Id, stored.Id);
        Assert.Equal(run.Branch, stored.Branch);
        Assert.Equal(run.WorktreePath, stored.WorktreePath);
        Assert.Single(await h.Store.ListRunsAsync());
    }

    [Fact]
    public async Task Retry_of_a_missing_run_gives_null()
    {
        await using var h = new Harness(startLoop: false);
        Assert.Null(await h.Scheduler.RetryAsync(99, null));
    }

    [Fact]
    public async Task Retry_refuses_a_run_in_another_state()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Done);
        await h.Store.SetRunStateAsync(run.Id, RunState.Queued);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal($"Run #{run.Id} is Queued. Only a failed or stopped run can be retried.", ex.Message);
    }

    [Fact]
    public async Task Retry_refuses_a_run_without_a_repository()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("text", "t", PbiSnapshot.Create("body"));
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunStateAsync(run.Id, RunState.Failed, "boom");

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal($"Run #{run.Id} has no repository. Only a repository run can be retried.", ex.Message);
    }

    [Fact]
    public async Task Retry_refuses_a_repository_that_is_no_longer_configured()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "gone", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunStateAsync(run.Id, RunState.Failed, "boom");

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal("Repository 'gone' is no longer configured.", ex.Message);
    }

    [Fact]
    public async Task Retry_refuses_a_run_whose_worktree_was_removed_by_clean()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Done);
        await h.Store.ClearRunWorktreeAsync(run.Id);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal($"The worktree of run #{run.Id} was removed by clean. It cannot be retried.", ex.Message);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Retry_opens_the_worktree_and_resets_it()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Done);

        await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal(["open", "reset"], h.Workspaces.Calls);
    }

    [Fact]
    public async Task Retry_with_a_worktree_that_cannot_be_opened_is_refused_and_keeps_the_state()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Done);
        h.Workspaces.Throws["open"] = new WorkspaceException("no such worktree");

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Contains("no such worktree", ex.Message);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Failed, stored.State);
        Assert.Equal("x", stored.FailureReason);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "retry");
    }

    [Fact]
    public async Task Retry_of_a_run_without_tasks_logs_from_the_start_with_the_note()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunStateAsync(run.Id, RunState.Failed, "investigation failed");

        await h.Scheduler.RetryAsync(run.Id, "try again");

        var line = Assert.Single(await RetryOutputAsync(h, run.Id));
        Assert.Equal("system", line.Kind);
        Assert.Equal("retry: from the start. Note: try again", line.Text);
    }

    [Fact]
    public async Task Retry_of_a_run_with_every_task_done_logs_final_verification_only()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Done, TaskState.Done);

        await h.Scheduler.RetryAsync(run.Id, null);

        var line = Assert.Single(await RetryOutputAsync(h, run.Id));
        Assert.Equal("system", line.Kind);
        Assert.Equal("retry: final verification only", line.Text);
        Assert.Equal(2, (await h.Store.ListTasksAsync(run.Id)).Count);
    }

    [Fact]
    public async Task Retry_of_a_replanned_run_whose_latest_plan_is_done_logs_final_verification_only()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Pending);
        await h.Store.SetTaskStateAsync(run.Id, 1, TaskState.Failed);
        var added = await h.Store.AddTasksAsync(run.Id, 2, [new TaskDraft("Task 2", "Do it.", ["AC1"], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, added[0].Number, FirstSha, ["b.cs"]);

        await h.Scheduler.RetryAsync(run.Id, null);

        var line = Assert.Single(await RetryOutputAsync(h, run.Id));
        Assert.Equal("retry: final verification only", line.Text);
    }

    private static async Task<IReadOnlyList<OutputEvent>> RetryOutputAsync(Harness h, long runId)
    {
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(runId), e => e.Stage == "retry");
        Assert.Equal("factory", execution.Role);
        return await h.Store.ListOutputAsync(execution.Id);
    }

    [Fact]
    public async Task Retry_of_a_run_that_failed_in_investigation_investigates_again()
    {
        await using var h = new Harness();
        Answer(h, Investigation("Only task"));
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        var earlier = await h.Store.AddExecutionAsync(run.Id, "investigate", "investigate", "sonnet");
        await h.Store.FinishExecutionAsync(earlier.Id, ExecutionState.Failed, 0, 0, "boom");
        await h.Store.SetRunStateAsync(run.Id, RunState.Failed, "investigation failed");

        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(2, executions.Count(e => e.Stage == "investigate"));
        Assert.Single(executions, e => e.Stage == "implement");
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Single(await h.Store.ListRunsAsync());
    }

    [Fact]
    public async Task Retry_of_a_run_with_every_task_done_runs_no_implement_step_but_the_review_panel()
    {
        await using var h = new Harness(review: true, reviewers: Panel(("code-quality", null)));
        Answer(h, Investigation("Only task"), (call, _, _) =>
        {
            if (call.Request.Role != "review") return Task.FromResult(Ok);
            return Task.FromResult(IsFinalReview(call.Request) ? FinalApprove
                : IsPanelReviewer(call.Request, "code-quality") ? PanelPass : Approve);
        });
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Done);

        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.DoesNotContain(executions, e => e.Stage == "implement");
        Assert.DoesNotContain(executions, e => e.Stage == "investigate");
        Assert.Single(executions, e => e.Stage == "review:code-quality#1");
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Equal(run.Branch, stored.Branch);
        Assert.Equal(run.WorktreePath, stored.WorktreePath);
        Assert.Single(await h.Store.ListRunsAsync());
    }

    [Fact]
    public async Task A_run_that_was_not_retried_has_no_retry_execution()
    {
        await using var h = new Harness();
        Answer(h, Investigation("Only task"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "retry");
    }
}
