using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(4, false, 2)] // Not one corrective attempt per miss.
    [InlineData(1, false, 1)] // Never borrow an attempt from another budget.
    [InlineData(4, true, 2)]
    public async Task Discovery_miss_with_no_edit_offers_one_bounded_action(int maximum, bool fixes, int expectedCalls)
    {
        await using var h = new Harness(maxAttempts: maximum, investigate: false, verify: BuildAndTest);
        h.Workspaces.ChangedFiles = fixes ? [[], ["change.cs"]] : [[]];
        h.Runner.Handler = async (call, index, _) =>
        {
            if (!fixes || index == 0)
            {
                await call.OnOutput(new("error", "Path does not exist.") { ToolOutcome = WorkspaceToolOutcome.LookupMiss });
                await call.OnOutput(new("tool", "workspace_search"));
            }
            return Ok;
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, fixes ? RunState.Succeeded : RunState.Failed);
        Assert.Equal(expectedCalls, h.Runner.Requests.Count);
        if (expectedCalls > 1) Assert.Contains("Locate the target with workspace_list or workspace_search", h.Runner.Requests[1].Prompt);
        var first = (await h.Store.ListExecutionsAsync(run.Id)).First(e => e.Stage == "implement");
        Assert.Contains(await h.Store.ListOutputAsync(first.Id), o => o.Kind == "workspace-tool-outcome" && o.Text == "LookupMiss");
        if (fixes)
        {
            Assert.Equal([Build, Test], h.Commands.CommandLines);
            Assert.Single(h.Workspaces.CommitMessages);
        }
        else
        {
            Assert.Contains("returned without edits after a workspace lookup", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            Assert.Empty(h.Commands.CommandLines);
            Assert.Empty(h.Workspaces.CommitMessages);
        }
    }

    [Theory]
    [InlineData("denied", "no-edit-after-denial", "was denied", "no edit after denied write")]
    [InlineData("unknown", "tool-failure", "tool or provider error", "unclassified tool or provider error")]
    [InlineData("provider", null, "provider interrupted", "provider failure")]
    [InlineData("worker", null, "invalid protocol", "worker failure")]
    public async Task Lookup_miss_does_not_mask_other_failures(string cause, string? reason, string diagnostic, string recovery)
    {
        await using var h = new Harness(maxAttempts: 4, investigate: false);
        h.Workspaces.ChangedFiles = [[]];
        h.Runner.Handler = async (call, _, _) =>
        {
            await call.OnOutput(new("error", "Path does not exist.") { ToolOutcome = WorkspaceToolOutcome.LookupMiss });
            if (cause == "provider") return new AgentResult(false, diagnostic, 1, 1) { FailureOrigin = AgentFailureOrigin.Provider };
            if (cause == "worker") return new AgentResult(false, diagnostic, 1, 1) { FailureOrigin = AgentFailureOrigin.Worker };
            // Legacy or unknown errors keep the old fail-closed route, even with identical prose.
            await call.OnOutput(new("error", "Path does not exist.") { ToolOutcome = cause == "denied" ? WorkspaceToolOutcome.EditDenied : null });
            return Ok;
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Contains(diagnostic, (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var feedback = await h.Store.ListFeedbackAsync(run.Id);
        if (reason is null) Assert.Empty(feedback);
        else Assert.Equal(reason, Assert.Single(feedback).Feedback.Reason);
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement");
        Assert.Contains(await h.Store.ListOutputAsync(execution.Id), e => e.Kind == "system" && e.Text.StartsWith("recovery: " + recovery, StringComparison.Ordinal));
        Assert.Single(h.Runner.Requests);
        Assert.Empty(h.Workspaces.CommitMessages);
    }
}
