using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    // AC1 is done. AC2 is claimed met; the new owner of the blocker covers AC3.
    private static AgentResult ReplacementProposal(int count, bool assignBlocker = true) => Replanned(JsonSerializer.Serialize(new
    {
        solvable = true, reason = "Separate the remaining work.", planChange = "scope", met = new[] { "AC2" },
        tasks = Enumerable.Range(1, count).Select(i => new
        {
            title = $"Part {i}", criteria = new[] { "AC3" },
            blockerIds = i == 1 && assignBlocker ? new[] { "CURRENT-BLOCKER" } : []
        })
    }));

    [Theory]
    [InlineData(4, 1, 6, 1, false)] // Also exceeds remaining capacity (4 minus one completed task).
    [InlineData(8, null, 4, 3, false)] // Only the default proposal cap is exceeded.
    [InlineData(4, 1, 6, 1, true)] // Cleanup failure must not hide the policy decision.
    public async Task Over_cap_proposal_is_terminal(int maxTasks, int? cap, int proposed, int expectedCap, bool resetFails)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1,
            maxTasks: maxTasks, maxNewTasksPerReplan: cap);
        AnswerReviewReplan(h, ThreeTasks, ReplacementProposal(proposed));
        if (resetFails) h.Workspaces.ThrowsOnCall["reset"] = (1, new WorkspaceException("locked worktree"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Single(h.Runner.Requests, IsReplan);
        var row = Assert.Single(await h.Store.ListReplansAsync(run.Id));
        Assert.False(row.Solvable);
        Assert.Empty(row.Met);
        Assert.Equal(new ReplanLimits(expectedCap, h.Config.MaxReplacedTasksPerRun), row.Limits);
        Assert.Contains($"{proposed} new tasks", row.Reason);
        Assert.Contains($"maxNewTasksPerReplan {expectedCap}", row.Reason);
        var reason = await ReasonOf(h, run.Id);
        Assert.Contains(row.Reason, reason);
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("locked worktree", reason);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Pending], await States(h, run.Id));
        Assert.Equal(4, RequestsOf(h, "implement").Count); // One accepted task and the failed task's three attempts.
    }

    [Theory]
    [InlineData(6, true, "more than maxTasks 3")] // Six equals the proposal cap but exceeds capacity.
    [InlineData(1, false, "unassigned blockers")] // Above both numeric limits, but not a valid proposal.
    public async Task Correctable_proposal_still_requests_a_correction(int cap, bool assignBlocker, string rejection)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxReplans: 1,
            maxTasks: 4, maxNewTasksPerReplan: cap);
        AnswerReviewReplan(h, ThreeTasks, ReplacementProposal(6, assignBlocker), ReplacementProposal(1));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var requests = h.Runner.Requests.Where(IsReplan).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Contains(rejection, requests[1].Prompt);
        Assert.True(Assert.Single(await h.Store.ListReplansAsync(run.Id)).Solvable);
    }
}
