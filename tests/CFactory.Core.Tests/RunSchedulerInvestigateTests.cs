using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Repository runs whose repository has investigate on: the investigate step before implement.</summary>
public partial class RunSchedulerTests
{
    private static readonly AgentResult ClearInvestigation = new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}],"gaps":[]}""");

    private static readonly AgentResult BlockingInvestigation = new(true, null, 5, 3,
        """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"review"}]""" +
        ""","gaps":[{"severity":"blocking","criterion":"AC1","problem":"Which button?"}]}""");

    private static readonly AgentResult UnreadableInvestigation = new(true, null, 5, 3, "sorry");

    private static async Task<List<AgentExecution>> Investigations(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "investigate")];

    /// <summary>A harness whose fake runner does not answer the investigation itself: the test scripts every call.</summary>
    private static Harness Investigating(bool investigate = true, IReadOnlyList<VerifyCommand>? verify = null)
    {
        var h = new Harness(investigate: investigate, verify: verify);
        h.Runner.AnswersInvestigation = false;
        return h;
    }

    private sealed class ClarifyingStep : IFactoryStep
    {
        public string Name => "clarify";
        public Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct) =>
            Task.FromResult(StepResult.Clarify("Needs clarification: 1 blocking gap."));
    }

    [Fact]
    public async Task A_factory_step_that_asks_for_clarification_succeeds_and_ends_the_run()
    {
        await using var h = new Harness(steps: [new ClarifyingStep(), new TestStep("after", "summarise")]);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        Assert.Equal("Needs clarification: 1 blocking gap.", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id));
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        Assert.Null(execution.Error);
        Assert.Empty(h.Runner.Calls);
    }

    [Fact]
    public async Task A_clear_investigation_stores_the_specification_and_the_run_goes_on()
    {
        await using var h = Investigating();
        h.Runner.Script(ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "commit"], executions.Select(e => e.Stage));
        var investigate = executions[2];
        Assert.Equal(ExecutionState.Succeeded, investigate.State);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.Clear, specification.Outcome);
        Assert.Equal(investigate.Id, specification.ExecutionId);
        Assert.Equal("Logout works.", Assert.Single(specification.Criteria).Text);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        var request = h.Runner.Requests[0];
        Assert.Equal("investigate", request.Role);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal(stored.WorktreePath, request.WorkingDirectory);
        Assert.Contains("the PBI body", request.Prompt);
        Assert.Equal("implement", h.Runner.Requests[1].Role);
        Assert.Contains("<specification>", h.Runner.Requests[1].Prompt);
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);

        Assert.Equal(
            [
                ("system", "investigate"),
                ("system", "criterion AC1 [review]: Logout works."),
                ("system", "investigation: clear (1 criteria, 0 notes)"),
            ],
            (await OutputOf(h.Store, investigate)).Where(o => o.Kind == "system"));
    }

    [Fact]
    public async Task A_blocking_gap_ends_the_run_as_needs_clarification()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.NeedsClarification, stored.State);
        Assert.Equal("Needs clarification: 1 blocking gap.", stored.FailureReason);
        Assert.Null(stored.WorktreePath);
        Assert.Equal("cfactory/run-1", stored.Branch);
        Assert.Null(stored.CommitSha);

        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate"], executions.Select(e => e.Stage));
        Assert.Equal(ExecutionState.Succeeded, executions[2].State);
        Assert.Null(executions[2].Error);
        Assert.Single(h.Runner.Calls);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.NeedsClarification, specification.Outcome);
        Assert.Equal(executions[2].Id, specification.ExecutionId);

        Assert.Equal([(h.RepoPath, Path.Combine(h.WorktreeRoot, $"run-{run.Id}"), (string?)"cfactory/run-1")], h.Workspaces.Removed);
        Assert.Single(h.Workspaces.Calls, c => c == "remove");
        Assert.DoesNotContain("commit", h.Workspaces.Calls);

        var lines = (await OutputOf(h.Store, executions[2])).Where(o => o.Kind == "system").ToList();
        Assert.Equal(
            [
                ("system", "investigate"),
                ("system", "criterion AC1 [review]: Logout works."),
                ("system", "gap [blocking] AC1: Which button?"),
                ("system", "investigation: needs clarification (1 blocking gaps)"),
            ],
            lines);
        Assert.Equal(RunState.NeedsClarification, h.Notifier.StatesOf(run.Id)[^1]);
        Assert.Null(h.Notifier.Runs.Last(r => r.Id == run.Id).WorktreePath);
    }

    [Fact]
    public async Task Two_blocking_gaps_are_counted_in_the_reason()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"criteria":[],"gaps":[{"severity":"blocking","criterion":null,"problem":"Outside this repository."}]}"""));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        Assert.Equal("Needs clarification: 2 blocking gaps.", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        var lines = await OutputOf(h.Store, investigate);
        Assert.Contains(("system", "gap [blocking]: Outside this repository."), lines);
        Assert.Contains(("system", "investigation: needs clarification (2 blocking gaps)"), lines);
    }

    [Fact]
    public async Task A_failed_worktree_removal_keeps_the_state_and_writes_a_line()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation);
        h.Workspaces.Throws["remove"] = new WorkspaceException("locked");

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.NeedsClarification);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal("Needs clarification: 1 blocking gap.", stored.FailureReason);
        Assert.Equal(Path.Combine(h.WorktreeRoot, $"run-{run.Id}"), stored.WorktreePath);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(ExecutionState.Succeeded, investigate.State);
        Assert.Equal(("system", $"Worktree could not be removed: locked. Remove it later with: cfactory clean {run.Id}"),
            (await OutputOf(h.Store, investigate))[^1]);
    }

    [Fact]
    public async Task Notes_and_manual_criteria_never_stop_a_run()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"The button looks right.","check":"manual"}]""" +
            ""","gaps":[{"severity":"note","criterion":null,"problem":"Colour not given.","assumption":"Grey."}]}"""), Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var specification = await h.Store.GetSpecificationAsync(run.Id);
        Assert.NotNull(specification);
        Assert.Equal(SpecificationOutcome.Clear, specification.Outcome);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        var lines = await OutputOf(h.Store, investigate);
        Assert.Contains(("system", "criterion AC1 [manual]: The button looks right."), lines);
        Assert.Contains(("system", "gap [note]: Colour not given."), lines);
        Assert.Equal(("system", "investigation: clear (1 criteria, 1 notes)"), lines[^1]);
        Assert.Empty(h.Workspaces.Removed);
        Assert.Single(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task An_unreadable_result_is_investigated_once_more()
    {
        await using var h = Investigating();
        h.Runner.Script(UnreadableInvestigation, ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], investigations.Select(e => e.State));
        Assert.Equal(["result unreadable", null], investigations.Select(e => e.Error));
        Assert.Equal([1, 2], investigations.Select(e => e.Attempt));
        Assert.Equal(("system", "investigation: result unreadable, running the investigation once more"),
            (await OutputOf(h.Store, investigations[0]))[^1]);
        Assert.Equal(h.Runner.Requests[0].Prompt, h.Runner.Requests[1].Prompt);

        Assert.Equal(investigations[1].Id, (await h.Store.GetSpecificationAsync(run.Id))!.ExecutionId);
        // The investigation's own re-run is not a rejected implement attempt.
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(1, implement.Attempt);
        Assert.Equal(("system", "implement, attempt 1 of 3"), (await OutputOf(h.Store, implement))[0]);
    }

    [Fact]
    public async Task Two_unreadable_results_fail_the_run()
    {
        await using var h = Investigating();
        h.Runner.Script(UnreadableInvestigation, UnreadableInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'investigate' failed: investigation produced no result", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
        Assert.Equal(2, h.Runner.Calls.Count);
        var investigations = await Investigations(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Failed], investigations.Select(e => e.State));
        // Only the first unreadable result promises another investigation.
        Assert.DoesNotContain(("system", "investigation: result unreadable, running the investigation once more"),
            await OutputOf(h.Store, investigations[1]));
        Assert.Empty(h.Workspaces.Removed);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_investigator_error_fails_the_run_without_a_retry()
    {
        await using var h = Investigating();
        h.Runner.Script(new AgentResult(false, "usage limit", 2, 1), ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'investigate' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal(ExecutionState.Failed, investigate.State);
        Assert.Equal("usage limit", investigate.Error);
        Assert.Single(h.Runner.Calls);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task A_stop_during_investigation_stops_the_run()
    {
        await using var h = Investigating();
        h.Runner.Handler = async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ClearInvestigation;
        };

        var run = await h.SubmitRepoRunAsync();
        var call = await h.Runner.WaitForCallAsync(0);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        Assert.True(call.SawCancellation);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Investigations(h.Store, run.Id)).State);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Empty(await Implements(h.Store, run.Id));
    }

    [Fact]
    public async Task A_stop_that_lands_with_a_needs_clarification_result_wins()
    {
        await using var h = Investigating();
        h.Runner.Script(BlockingInvestigation);
        h.Workspaces.Delays["remove"] = Timeout.InfiniteTimeSpan;

        var run = await h.SubmitRepoRunAsync();
        await h.Workspaces.WaitForCallAsync("remove");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Stopped, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.DoesNotContain(RunState.NeedsClarification, h.Notifier.StatesOf(run.Id));
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Investigations(h.Store, run.Id)).State);
    }

    [Fact]
    public async Task Investigation_off_for_the_repository_means_no_investigate_step()
    {
        await using var h = Investigating(investigate: false);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal(["load-rules", "prepare-workspace", "implement", "commit"],
            (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage));
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        var request = Assert.Single(h.Runner.Requests);
        Assert.Equal("implement", request.Role);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(new ImplementStep([]).BuildPrompt(new RunContext(stored, stored.WorktreePath!), []), request.Prompt);
    }

    [Fact]
    public async Task A_run_without_a_repository_is_not_investigated()
    {
        await using var h = Investigating();
        h.Runner.Script(Ok);

        var run = await h.Scheduler.SubmitAsync("text", "t", "body");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Equal("summarise", Assert.Single(await h.Store.ListExecutionsAsync(run.Id)).Stage);
        Assert.Equal("summarise", Assert.Single(h.Runner.Requests).Role);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
    }

    [Fact]
    public async Task The_investigate_execution_records_its_model_and_tokens()
    {
        await using var h = Investigating();
        h.Config.Models["investigate"] = "opus";
        h.Runner.Script(ClearInvestigation, Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var investigate = Assert.Single(await Investigations(h.Store, run.Id));
        Assert.Equal("investigate", investigate.Role);
        Assert.Equal("opus", investigate.Model);
        Assert.Equal(1, investigate.Attempt);
        Assert.Equal((5, 3), (investigate.InputTokens, investigate.OutputTokens));
        Assert.Equal("opus", h.Runner.Requests[0].Model);
    }

    [Fact]
    public async Task A_test_criterion_is_stored_as_review_when_the_repository_has_no_verify_commands()
    {
        var testCriterion = new AgentResult(true, null, 5, 3,
            """{"summary":"S","criteria":[{"id":"AC1","text":"Logout works.","check":"test"}],"gaps":[]}""");

        await using (var h = Investigating())
        {
            h.Runner.Script(testCriterion, Ok);
            var run = await h.SubmitRepoRunAsync();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

            var specification = (await h.Store.GetSpecificationAsync(run.Id))!;
            Assert.Equal(CriterionCheck.Review, Assert.Single(specification.Criteria).Check);
            Assert.Equal(GapSeverity.Note, Assert.Single(specification.Gaps).Severity);
            Assert.Contains("This repository has no verify commands", h.Runner.Requests[0].Prompt);
        }

        await using (var h = Investigating(verify: BuildAndTest))
        {
            h.Runner.Script(testCriterion, Ok);
            var run = await h.SubmitRepoRunAsync();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

            Assert.Equal(CriterionCheck.Test, Assert.Single((await h.Store.GetSpecificationAsync(run.Id))!.Criteria).Check);
            Assert.Contains("<verify>", h.Runner.Requests[0].Prompt);
        }
    }
}
