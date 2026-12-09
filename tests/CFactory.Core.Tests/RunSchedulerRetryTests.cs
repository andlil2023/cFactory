using System.Text.Json;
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
            {
                if (tasks[i] == TaskState.Done) await h.Store.SetTaskDoneAsync(run.Id, i + 1, FirstSha, ["a.cs"]);
                else if (tasks[i] != TaskState.Pending) await h.Store.SetTaskStateAsync(run.Id, i + 1, tasks[i]);
            }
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
    public async Task Retry_across_backends_does_not_reset_the_worktree_or_requeue()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", h.RepoPath,
            agentBackend: AgentBackends.Pi);
        await h.Store.SetRunWorkspaceAsync(run.Id, "test", RetryWorktree);
        await h.Store.SetRunStateAsync(run.Id, RunState.Stopped);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));
        Assert.Contains("requires 'pi'", ex.Message);
        Assert.Empty(h.Workspaces.Calls);
        Assert.Empty(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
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

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    public async Task Retry_of_a_benchmark_run_opens_the_worktree_from_its_base_commit(RunState state)
    {
        await using var h = new Harness(startLoop: false);
        var run = h.Store.AddBenchRun("bench:case-a#1", "title", PbiSnapshot.Create("body"), "r", h.RepoPath, "fe1b92d", 7);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", RetryWorktree);
        await h.Store.SetRunStateAsync(run.Id, state, state == RunState.Failed ? "x" : null);

        await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal(["fe1b92d"], h.Workspaces.Bases);
    }

    [Theory]
    [InlineData(null, "main")]
    [InlineData("fedcba9876543210fedcba9876543210fedcba98", "fedcba9876543210fedcba9876543210fedcba98")]
    public async Task Retry_opens_from_the_saved_base_or_falls_back_to_the_local_branch(string? savedBase, string expected)
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Done);
        await h.Store.SetRunWorkspaceAsync(run.Id, run.Branch!, run.WorktreePath!, savedBase);

        await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal([expected], h.Workspaces.Bases);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_preserves_verification_obligations_and_final_review_can_still_reject(bool legacy)
    {
        await using var h = new Harness(startLoop: false, review: true, verify: BuildAndTest);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("An explicit unit test is required"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", RetryWorktree);
        var plan = legacy ? null : new VerificationPlan("boundary", "unknown", "PBI requires unit test", "unit", "Task 1");
        await h.Store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Required unit test", null, CriterionCheck.Test, "unit test", plan)], [], []));
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Task 1", "Do it", ["AC1"], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, FirstSha, ["a.cs"]);
        await h.Store.SetRunStateAsync(run.Id, RunState.Failed, "interrupted before final review");
        Answer(h, Investigation("unused"), (call, _, _) => Task.FromResult(IsFinalReview(call.Request) ? FinalUnmet : Approve));

        await h.Scheduler.RetryAsync(run.Id, null);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        var criterion = Assert.Single((await h.Store.GetSpecificationAsync(run.Id))!.Criteria);
        Assert.Equal(CriterionCheck.Test, criterion.Check);
        Assert.Equal(plan, criterion.Verification);
        var prompt = Assert.Single(h.Runner.Requests, IsFinalReview).Prompt;
        Assert.Contains("Required unit test", prompt);
        Assert.Contains(legacy ? "unknown" : "PBI requires unit test", prompt);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role is "implement" or "investigate");
        var final = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null);
        Assert.False(final.Approved);
        Assert.False(Assert.Single(final.Criteria).Met);
        Assert.Equal(TaskState.Done, Assert.Single(await h.Store.ListTasksAsync(run.Id)).State);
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
    public async Task Retry_replaces_a_failed_task_and_keeps_the_pending_one_behind_it()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Done, TaskState.Failed, TaskState.Pending);

        await h.Scheduler.RetryAsync(run.Id, "use the helper");

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(5, tasks.Count);
        Assert.Equal(TaskState.Done, tasks[0].State);
        Assert.Equal(TaskState.Replaced, tasks[1].State);
        Assert.Equal(TaskState.Replaced, tasks[2].State);
        Assert.Equal("Task 2", tasks[3].Title);
        Assert.Equal(TaskState.Pending, tasks[3].State);
        Assert.Contains("Do it.", tasks[3].Description);
        Assert.Contains("verify failed", tasks[3].Description);
        Assert.Contains("use the helper", tasks[3].Description);
        Assert.Equal("Task 3", tasks[4].Title);
        Assert.Equal("Do it.", tasks[4].Description);
        var line = Assert.Single(await RetryOutputAsync(h, run.Id));
        Assert.StartsWith("retry: 2 task(s) to run again", line.Text);
    }

    [Fact]
    public async Task Retry_sends_the_saved_singleton_description_and_note_to_both_roles()
    {
        const string note = "Keep the violet retry marker intact.";
        await using var h = new Harness(review: true, maxReplans: 0);
        Answer(h, Investigation("Only task"),
            (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Failed);
        var original = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Null(original.Evidence);
        Assert.DoesNotContain(note, original.Description);
        Assert.DoesNotContain(note, "the PBI body");

        await h.Scheduler.RetryAsync(run.Id, note);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var saved = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.State == TaskState.Done);
        Assert.Null(saved.Evidence);
        Assert.Contains(original.Description, saved.Description);
        Assert.Contains(note, saved.Description);
        var implement = Assert.Single(RequestsOf(h, "implement")).Prompt;
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r)).Prompt;
        foreach (var prompt in new[] { implement, review })
        {
            using var json = JsonDocument.Parse(TaskBlockOf(prompt)["<task>".Length..]);
            Assert.Equal(saved.Title, json.RootElement.GetProperty("title").GetString());
            Assert.Equal(saved.Description, json.RootElement.GetProperty("description").GetString());
            Assert.False(json.RootElement.TryGetProperty("evidence", out _));
        }
    }

    [Fact]
    public async Task Retry_copies_each_tasks_evidence_without_changing_pending_or_blocked_descriptions()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed");
        var failed = new TaskEvidence("AC1", "failed condition", "failed result");
        var pending = new TaskEvidence("AC1", "pending condition", "pending result");
        var blocked = new TaskEvidence("AC1", "blocked condition", "blocked result");
        await h.Store.AddTasksAsync(run.Id, 1,
        [
            new TaskDraft("Done", "Done description", ["AC1"], []),
            new TaskDraft("Failed", "Failed description", ["AC1"], ["failed-area"], FixRound: 2, Evidence: failed),
            new TaskDraft("Pending", "Pending description", ["AC1"], ["pending-area"], FixRound: 3, Evidence: pending),
            new TaskDraft("Blocked", "Blocked description", ["AC1"], ["blocked-area"], FixRound: 4, BlockedOn: "dependency", BlockedReason: "waiting", Evidence: blocked),
        ]);
        await h.Store.SetTaskStateAsync(run.Id, 1, TaskState.Done);
        await h.Store.SetTaskStateAsync(run.Id, 2, TaskState.Failed);

        await h.Scheduler.RetryAsync(run.Id, "try again");

        var all = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Done, all[0].State);
        Assert.All(all.Skip(1).Take(3), t => Assert.Equal(TaskState.Replaced, t.State));
        var copies = all.Where(t => t.Number > 4).ToList();
        Assert.Equal(new[] { "Failed", "Pending", "Blocked" }, copies.Select(t => t.Title));
        Assert.Equal(new int?[] { 2, 3, 4 }, copies.Select(t => t.FixRound));
        Assert.Equal(new[] { "failed-area", "pending-area", "blocked-area" }, copies.Select(t => Assert.Single(t.Areas)));
        Assert.All(copies, t => Assert.Equal("AC1", Assert.Single(t.Criteria)));
        Assert.Contains("verify failed", copies[0].Description);
        Assert.Equal(3, copies.Count);
        Assert.Equal(new[] { failed, pending, blocked }, copies.Select(t => t.Evidence));
        Assert.Contains("Developer's note: try again", copies[0].Description);
        Assert.Equal("Pending description", copies[1].Description);
        Assert.Equal("Blocked description", copies[2].Description);
        Assert.Equal(TaskState.Blocked, copies[2].State);
        Assert.Equal("dependency", copies[2].BlockedOn);
        Assert.Equal("waiting", copies[2].BlockedReason);
    }

    [Fact]
    public async Task Retry_of_a_stopped_task_says_it_was_stopped_by_the_developer()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Stopped, null, TaskState.Running);

        await h.Scheduler.RetryAsync(run.Id, null);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Replaced, tasks[0].State);
        Assert.Contains("stopped by the developer", tasks[1].Description);
        Assert.DoesNotContain("Developer's note", tasks[1].Description);
    }

    [Fact]
    public async Task Retry_runs_only_the_new_tasks_in_order_and_ends_succeeded()
    {
        await using var h = new Harness();
        Answer(h, Investigation("Only task"));
        var run = await SeedEndedRunAsync(h, RunState.Failed, "verify failed", TaskState.Done, TaskState.Failed, TaskState.Pending);

        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implemented = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement").Select(e => e.Task).ToList();
        Assert.Equal<int?>([4, 5], implemented);
        Assert.Equal(
            [TaskState.Done, TaskState.Replaced, TaskState.Replaced, TaskState.Done, TaskState.Done],
            (await h.Store.ListTasksAsync(run.Id)).Select(t => t.State));
        Assert.Equal(RunState.Succeeded, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task The_new_task_gets_the_full_number_of_attempts()
    {
        await using var h = new Harness(maxAttempts: 2, verify: BuildAndTest);
        Answer(h, Investigation("Only task"));
        h.Commands.On(Build, FakeCommand.Fail(1), FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Pass());
        var run = await SeedEndedRunAsync(h, RunState.Failed, "build failed", TaskState.Failed);
        // The original task used up all its attempts before the retry.
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var earlier = await h.Store.AddExecutionAsync(run.Id, "implement", "implement", "sonnet", attempt, task: 1);
            await h.Store.FinishExecutionAsync(earlier.Id, ExecutionState.Failed, 0, 0, null);
            await h.Store.AddFeedbackAsync(run.Id, "implement",
                new AttemptFeedback(attempt, "build", "build failed", "sum", "details", []), task: 1);
        }

        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implement = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement" && e.Task != 1).ToList();
        Assert.All(implement, e => Assert.Equal(2, e.Task));
        Assert.Equal([1, 2], implement.Select(e => e.Attempt));
        Assert.Equal(("system", "implement, attempt 1 of 2"), (await OutputOf(h.Store, implement[0]))[0]);
    }

    [Fact]
    public async Task A_retry_whose_queueing_fails_is_logged_failed_and_can_be_retried_again()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(startLoop: false, wrapStore: inner => flaky = new FlakyRunStore(inner));
        var run = await SeedEndedRunAsync(h, RunState.Failed, "build failed", TaskState.Failed);
        flaky.FailSetStateTo = RunState.Queued;

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(run.Id))!.State);
        var failed = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "retry");
        Assert.Equal(ExecutionState.Failed, failed.State);

        flaky.FailSetStateTo = null;
        await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(run.Id))!.State);
        var retries = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "retry").ToList();
        Assert.Equal(ExecutionState.Succeeded, retries[^1].State);
        Assert.Equal(("system", "retry: 1 task(s) to run again"), (await OutputOf(h.Store, retries[^1]))[0]);
        Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.State == TaskState.Pending);
    }

    [Fact]
    public async Task A_retried_run_counts_legacy_replans_without_an_execution()
    {
        await using var h = new Harness(maxReplans: 1, verify: BuildAndTest);
        AnswerReplan(h, Investigation("Only task"), Replanned(
            """{"solvable":false,"reason":"No."}"""));
        h.Commands.On(Build, FakeCommand.Fail(1), FakeCommand.Fail(1), FakeCommand.Fail(1));
        var run = await SeedEndedRunAsync(h, RunState.Failed, "task failed", TaskState.Failed);
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Overlap", "", ["AC1"], [])]);
        await h.Store.AddReplanAsync(run.Id, new Replan(1, 1, 0, true, "earlier", []));

        await h.Scheduler.RetryAsync(run.Id, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Empty(await ReplanExecutions(h.Store, run.Id));
        Assert.Contains("Lifetime replan budget exhausted (1/1)", await ReasonOf(h, run.Id));
        Assert.Single(await h.Store.ListReplansAsync(run.Id));
    }

    [Fact]
    public async Task Retry_keeps_the_feedback_reviews_and_executions_of_earlier_attempts()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedEndedRunAsync(h, RunState.Failed, "x", TaskState.Failed);
        await h.Store.AddFeedbackAsync(run.Id, "implement", new AttemptFeedback(1, "check", "build failed", "sum", "details", ["a.cs"]), 1);
        await h.Store.AddReviewAsync(run.Id, new Review(1, 0, false, "bad", [], [], Task: 1));
        var earlier = await h.Store.AddExecutionAsync(run.Id, "implement", "implement", "sonnet");
        await h.Store.FinishExecutionAsync(earlier.Id, ExecutionState.Failed, 0, 0, "boom");
        var feedbackBefore = (await h.Store.ListStoredFeedbackAsync(run.Id)).Select(f => (f.Step, f.Task, f.Feedback.Attempt, f.Feedback.Reason, f.Feedback.Details)).ToList();
        var reviewsBefore = (await h.Store.ListReviewsAsync(run.Id)).Select(r => (r.Id, r.Task, r.Summary)).ToList();
        var executionsBefore = (await h.Store.ListExecutionsAsync(run.Id)).Select(e => (e.Id, e.Stage, e.Task)).ToList();

        await h.Scheduler.RetryAsync(run.Id, null);

        Assert.Equal(feedbackBefore, (await h.Store.ListStoredFeedbackAsync(run.Id)).Select(f => (f.Step, f.Task, f.Feedback.Attempt, f.Feedback.Reason, f.Feedback.Details)));
        Assert.Equal(reviewsBefore, (await h.Store.ListReviewsAsync(run.Id)).Select(r => (r.Id, r.Task, r.Summary)));
        Assert.Equal(executionsBefore,
            (await h.Store.ListExecutionsAsync(run.Id)).Select(e => (e.Id, e.Stage, e.Task)).Take(executionsBefore.Count));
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
