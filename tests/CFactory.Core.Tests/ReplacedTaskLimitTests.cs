using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replan_may_replace_exactly_the_remaining_allowance_but_cannot_replan_again(bool failReplacement)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 4, maxReplacedTasksPerRun: 1);
        // Task 2 fails. Only pending task 3 will be marked Replaced, even though two new tasks are proposed.
        AnswerReviewReplan(h, ThreeTasks, (index, _) => Task.FromResult(index == 0 ? SplitInTwo :
            Replanned("""{"solvable":false,"reason":"No further plan."}""")), failingTasks: failReplacement ? [2, 4] : [2]);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, failReplacement ? RunState.Failed : RunState.Succeeded);

        Assert.Single(h.Runner.Requests, IsReplan);
        var decision = Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.True(decision.Solvable);
        Assert.Equal(new ReplanLimits(3, 1), decision.Limits);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(3, Assert.Single(tasks, t => t.State == TaskState.Replaced).Number);
        Assert.Equal(2, tasks.Count(t => t.Plan == 2));
        if (failReplacement) Assert.Contains("maxReplacedTasksPerRun 1", await ReasonOf(h, run.Id));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Empty_replacement_cost_still_requires_an_unexhausted_budget(int cap, bool dispatched)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 2, maxReplacedTasksPerRun: cap);
        var initial = PlanOf(("Accepted", ["AC1"]), ("Last", ["AC2", "AC3"]));
        AnswerReviewReplan(h, initial, Replanned("""{"solvable":false,"reason":"Operator decision required."}"""));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(dispatched ? 1 : 0, (await ReplanExecutions(h.Store, run.Id)).Count);
        Assert.Equal([TaskState.Done, TaskState.Failed], await States(h, run.Id));
        Assert.Contains(dispatched ? "Operator decision required." : "maxReplacedTasksPerRun 0", await ReasonOf(h, run.Id));
    }

    [Fact]
    public async Task Replan_that_would_replace_too_many_pending_and_blocked_rows_never_dispatches()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 2,
            maxReplacedTasksPerRun: 1, dependencies: ServerApiDependency);
        var initial = BlockingPlan(("First", "AC1", null), ("Second", "AC2,AC3", null),
            ("Pending", "AC3", null), ("Blocked", "AC3", "serverAPI"));
        AnswerReviewReplan(h, initial, Replanned("""{"solvable":false,"reason":"No plan."}"""));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.DoesNotContain(h.Runner.Requests, IsReplan);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending, TaskState.Blocked], await States(h, run.Id));
        var reason = await ReasonOf(h, run.Id);
        Assert.Contains("0 already replaced", reason);
        Assert.Contains("2 more", reason);
        Assert.Contains("maxReplacedTasksPerRun 1", reason);
    }
}
