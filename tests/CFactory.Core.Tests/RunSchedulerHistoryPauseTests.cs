using CFactory.Core;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Limited_successor_preserves_rejected_pass_history(bool repair)
    {
        var time = new FakeTimeProvider(LimitNow);
        await using var h = new Harness(verify: BuildAndTest, investigate: false, maxAttempts: 2,
            maxVerifyRepairs: repair ? 1 : 0, time: time);
        h.Workspaces.ChangedFiles = [["pass.cs"]];
        h.Runner.Script(new AgentResult(true, null, 0, 0, "completed pass"), Limited(), Ok);
        h.Commands.On(Build, FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await WaitForPausesAsync(h, run.Id, 1);
        time.Advance(TimeSpan.FromMinutes(30));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(3, h.Runner.Requests.Count);
        Assert.DoesNotContain(HistoryStart, h.Runner.Requests[0].Prompt);
        foreach (var request in h.Runner.Requests.Skip(1))
        {
            using var history = History(request.Prompt);
            Assert.Equal("completed pass", history.RootElement.GetProperty("finalText").GetString());
            Assert.Equal(new[] { "pass.cs" }, history.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
            Assert.Contains("compiler failure", request.Prompt);
        }
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement").ToArray();
        Assert.Equal(repair ? new[] { 1, 1 } : new[] { 1, 2, 2 }, executions.Select(e => e.Attempt));
    }
}
