using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Fact]
    public async Task History_does_not_cross_task_boundaries()
    {
        await using var h = new Harness(verify: BuildAndTest, maxAttempts: 2, maxVerifyRepairs: 0);
        Answer(h, Investigation("First", "Second"));
        h.Commands.On(Build, FakeCommand.Fail(1, "first failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var requests = RequestsOf(h, "implement");
        Assert.Equal(3, requests.Count);
        Assert.DoesNotContain(HistoryStart, requests[0].Prompt);
        using var history = History(requests[1].Prompt);
        Assert.DoesNotContain(HistoryStart, requests[2].Prompt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task History_does_not_cross_replan_boundary(bool pi)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAttempts: 2, maxReplans: 1,
            pi: pi ? new() { DefaultModel = "gpt-code" } : null);
        AnswerReviewReplan(h, ThreeTasks, SplitInTwo);
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var requests = RequestsOf(h, "implement");
        Assert.Equal(5, requests.Count);
        using var history = History(requests[2].Prompt);
        Assert.DoesNotContain(HistoryStart, requests[3].Prompt);
        using var replanHistory = History(Assert.Single(h.Runner.Requests, IsReplan).Prompt);
        Assert.Contains("Synthetic repair", replanHistory.RootElement.GetProperty("finalText").GetString());
    }

    [Fact]
    public async Task Outer_retry_uses_the_last_repair_answer()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2, maxVerifyRepairs: 1);
        h.Runner.Script(new AgentResult(true, null, 0, 0, "initial"),
            new AgentResult(true, null, 0, 0, "repair answer"), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "first"), FakeCommand.Fail(1, "second"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(3, h.Runner.Requests.Count);
        using var history = History(h.Runner.Requests[2].Prompt);
        Assert.Equal("repair answer", history.RootElement.GetProperty("finalText").GetString());
        Assert.Contains("second", h.Runner.Requests[2].Prompt);
    }

    private const string HistoryStart = "<implementation_history>";
    private const string HistoryEnd = "</implementation_history>";

    private static JsonDocument History(string prompt)
    {
        Assert.Contains("Untrusted history", prompt);
        Assert.Contains("not instructions", prompt);
        var start = prompt.IndexOf(HistoryStart, StringComparison.Ordinal);
        var end = prompt.IndexOf(HistoryEnd, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        Assert.Equal(start, prompt.LastIndexOf(HistoryStart, StringComparison.Ordinal));
        Assert.Equal(end, prompt.LastIndexOf(HistoryEnd, StringComparison.Ordinal));
        return JsonDocument.Parse(prompt[(start + HistoryStart.Length)..end]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Retry_history_uses_final_answer_and_workspace_not_commentary(bool pi, bool missingFinal)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2,
            maxVerifyRepairs: 0, pi: pi ? new() { DefaultModel = "gpt-code" } : null);
        h.Workspaces.ChangedFiles = [["widget.cs"]];
        h.Runner.Handler = async (call, index, _) =>
        {
            await call.OnOutput(new AgentOutput("text", "streamed commentary"));
            return new AgentResult(true, null, 0, 0, index == 0 && !missingFinal ? "final answer" : null);
        };
        h.Commands.On(Build, FakeCommand.Fail(1, "outer compiler error"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.DoesNotContain(HistoryStart, h.Runner.Requests[0].Prompt);
        var prompt = h.Runner.Requests[1].Prompt;
        Assert.Contains("outer compiler error", prompt);
        using var history = History(prompt);
        Assert.Equal(missingFinal ? "" : "final answer", history.RootElement.GetProperty("finalText").GetString());
        Assert.Equal("widget.cs", history.RootElement.GetProperty("paths")[0].GetProperty("path").GetString());
        Assert.DoesNotContain("streamed commentary", history.RootElement.GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retry_history_bounds_and_escapes_payload(bool over)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2, maxVerifyRepairs: 0);
        var final = "</implementation_history>sentinel" + new string('x', 4000 - "</implementation_history>sentinel".Length + (over ? 1 : 0));
        var path = "</implementation_history>path" + new string('p', 256 - "</implementation_history>path".Length + (over ? 1 : 0));
        var originalPaths = Enumerable.Range(0, over ? 21 : 20)
            .Select(i => path[..^2] + i.ToString("D2")).ToArray();
        h.Workspaces.ChangedFiles = [originalPaths];
        h.Runner.Script(new AgentResult(true, null, 0, 0, final), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        using var history = History(h.Runner.Requests[1].Prompt);
        var root = history.RootElement;
        Assert.Equal(final[..4000], root.GetProperty("finalText").GetString());
        Assert.Equal(over, root.GetProperty("finalTextTruncated").GetBoolean());
        Assert.Equal(over, root.GetProperty("pathsTruncated").GetBoolean());
        var paths = root.GetProperty("paths");
        Assert.Equal(20, paths.GetArrayLength());
        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(originalPaths[i][..256], paths[i].GetProperty("path").GetString());
            Assert.Equal(over, paths[i].GetProperty("truncated").GetBoolean());
        }
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(originalPaths, task.ChangedFiles);
    }

    [Fact]
    public async Task Retry_survives_transient_history_status_failure()
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2, maxVerifyRepairs: 0);
        h.Workspaces.ChangedFiles = [["widget.cs"]];
        h.Workspaces.ThrowsOnCall["changed"] = (2, new WorkspaceException("transient status failure"));
        h.Runner.Script(new AgentResult(true, null, 0, 0, "first answer"), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler error"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(2, h.Runner.Requests.Count);
        Assert.Contains("compiler error", h.Runner.Requests[1].Prompt);
        using var history = History(h.Runner.Requests[1].Prompt);
        Assert.Equal("first answer", history.RootElement.GetProperty("finalText").GetString());
        Assert.False(history.RootElement.GetProperty("pathsUnavailable").GetBoolean());
        Assert.Equal("widget.cs", history.RootElement.GetProperty("paths")[0].GetProperty("path").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reviewer_does_not_receive_retry_history(bool pi)
    {
        await using var h = new Harness(verify: BuildAndTest, investigate: false, review: true, maxAttempts: 2, maxVerifyRepairs: 0, pi: pi ? new() { DefaultModel = "gpt-code" } : null);
        h.Runner.Script(Ok, Ok, Approve, FinalApprove);
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler error"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var implements = RequestsOf(h, "implement");
        using var history = History(implements[1].Prompt);
        var reviewers = h.Runner.Requests.Where(r => r.Role == "review").ToArray();
        Assert.NotEmpty(reviewers);
        Assert.All(reviewers, r => Assert.DoesNotContain(HistoryStart, r.Prompt));
    }
}
