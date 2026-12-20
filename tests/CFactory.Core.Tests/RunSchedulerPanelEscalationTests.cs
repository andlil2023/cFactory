using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(true, true, 4, false)]
    [InlineData(true, false, 4, false)]
    [InlineData(false, true, 4, false)]
    [InlineData(false, false, 4, false)]
    [InlineData(true, false, 2, false)]
    [InlineData(true, true, 4, true)]
    public async Task Panel_blocked_handoff_escalates_before_the_existing_stop_without_extra_attempts(
        bool configured, bool repaired, int budget, bool pause)
    {
        var pi = new PiConfig { DefaultModel = "base", Models = new() };
        if (configured) pi.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        await using var h = new Harness(startLoop: false, review: true, investigate: false,
            verify: BuildAndTest, maxAttempts: budget, maxReplans: 2, pi: pi);
        var run = await h.SubmitRepoRunAsync();
        var finding = new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "Missing cleanup proof", "Observe the service boundary");
        var panelId = await h.Store.AddReviewAsync(run.Id, new Review(1, 9000, false, "panel", [], [finding])
            { Reviewer = "code-quality", Round = 1 });
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Fix", "Repair cleanup", [], [], FixRound: 1)
            { PanelAssignment = new PanelRepairAssignment([$"{panelId}:0"], []) }]);
        h.Commands.Choose = request =>
        {
            if (request.Args.Contains("--results-directory"))
            {
                Directory.CreateDirectory(request.WorkingDirectory);
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "Tests.csproj"), "<Project />");
                var binary = Path.Combine(request.WorkingDirectory, "Tests.dll");
                File.WriteAllBytes(binary, [1]);
                ConfiguredTestReport.Write(request, binary, ("Tests.Check", "Tests.Check", "Passed"));
            }
            return FakeCommand.Pass();
        };
        var writes = 0;
        var reviews = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "review") return Task.FromResult(++reviews == 1 ? Reject : Approve);
            writes++;
            Assert.Contains($"{panelId}:0", PanelReply.Ids(call.Request));
            if (writes == 3 && pause) return Task.FromResult(Limited());
            if (writes == 1 || writes >= 3 && repaired) return Task.FromResult(Ok with { FinalText = PanelReply.Success(call.Request) });
            var ids = PanelReply.Ids(call.Request);
            Assert.Contains("R", ids.Last());
            return Task.FromResult(Ok with { FinalText = JsonSerializer.Serialize(new
            {
                dispositions = ids.Select(id => new { id, status = id.StartsWith('R') ? "blocked" : "addressed",
                    impediment = "Service-level regression remains to implement", change = "Preserved original repair", reference = "a.cs:1" })
            }) });
        };
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        var succeeds = repaired && budget > 2;
        if (pause)
        {
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Paused);
            await h.Scheduler.ResumeAsync(run.Id);
        }
        await h.Notifier.WaitForRunStateAsync(run.Id, succeeds ? RunState.Succeeded : RunState.Failed);

        var writers = await Implements(h.Store, run.Id);
        Assert.Equal(budget == 2 ? 2 : pause ? 4 : 3, writers.Count);
        Assert.Equal(pause ? ["base", "base", "strong", "strong"] : budget == 2 ? ["base", "base"] : new[] { "base", "base", configured ? "strong" : "base" }, writers.Select(e => e.Model));
        Assert.Equal(pause ? [1, 2, 3, 3] : budget == 2 ? [1, 2] : new[] { 1, 2, 3 }, writers.Select(e => e.Attempt));
        Assert.Equal(writers.Select(e => e.Model), h.Runner.Requests.Where(r => r.Role == "implement").Select(r => r.Model));
        Assert.All(h.Runner.Requests.Where(r => r.Role == "review"), r => Assert.Equal("base", r.Model));
        Assert.Equal(succeeds ? 4 : 2, h.Commands.Requests.Count);
        Assert.Equal(succeeds ? 2 : 1, reviews);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("remove", h.Workspaces.Calls);
        Assert.Equal(succeeds ? 1 : 0, h.Workspaces.CommitMessages.Count);
        Assert.Equal(panelId, (await h.Store.ListReviewsAsync(run.Id)).First().Id);
        if (configured && budget > 2)
        {
            Assert.Contains(await h.Store.ListOutputAsync(writers[2].Id), o => o.Text.Contains("panel repair escalation"));
            Assert.Contains("Change strategy", h.Runner.Requests.Last(r => r.Role == "implement").Prompt);
        }
        if (!repaired && budget > 2) Assert.Contains("same blocked IDs", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }
}
