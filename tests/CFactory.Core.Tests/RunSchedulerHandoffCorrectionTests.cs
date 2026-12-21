using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(null, "base")]
    [InlineData("base", "base")]
    [InlineData("repo-strong", "repo-strong")]
    public async Task Only_the_read_only_correction_uses_the_run_scoped_escalation_model(string? escalation, string expected)
    {
        var pi = new PiConfig { DefaultModel = "base" };
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 2, pi: pi);
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "wrong-backend";
        if (escalation is not null)
        {
            pi.Models[FactoryConfig.ImplementEscalationKey] = "global";
            h.Config.Repos["r"].PiModels[FactoryConfig.ImplementEscalationKey] = escalation;
        }
        h.Workspaces.Snapshots = ["before", "after"];
        h.Runner.Handler = (call, index, _) => Task.FromResult(index switch
        {
            0 => Ok,
            1 => Reject,
            2 => Ok with { FinalText = "Here is the repair:\n" + CompleteRepairClaims(call.Request, Ok).FinalText },
            3 => CompleteRepairClaims(call.Request, Ok),
            _ => Approve
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var calls = h.Runner.Requests;
        Assert.Equal(["base", "base", "base", expected, "base"], calls.Select(r => r.Model));
        Assert.DoesNotContain("return ONLY the dispositions", calls[0].Prompt);
        Assert.Contains("short summary", calls[0].Prompt);
        Assert.All(calls.Skip(2).Take(2), request =>
        {
            Assert.EndsWith("No preface, summary, code fence or trailing text.", request.Prompt);
            Assert.DoesNotContain("finish with a short summary", request.Prompt);
        });
        Assert.Equal(ToolProfile.WorktreeRead, calls[3].Tools);
        Assert.Empty(calls[3].AllowedCommands);
        Assert.Null(calls[3].RunQuickCheck);
        Assert.Null(calls[3].RunTrackedQuickCheck);
        var correction = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "handoff-correction");
        Assert.Equal((expected, 2), (correction.Model, correction.Attempt));
        Assert.Contains(await h.Store.ListOutputAsync(correction.Id), o => o.Kind == "system" &&
            o.Text.Contains(expected) && o.Text.Contains(expected == "base" ? "no distinct" : "implement-escalation"));
        Assert.Equal(4, h.Commands.Requests.Count);
        Assert.Equal([false, true], (await h.Store.ListReviewsAsync(run.Id)).Select(r => r.Approved));
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Theory]
    [InlineData("base")]
    [InlineData("strong")]
    public async Task Explicit_resume_pin_survives_reopen_and_applies_to_the_correction(string pin)
    {
        await using var h = new TaskRecoveryHarness();
        h.Config.Models["implement"] = "base";
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        var failed = await h.FailAsync();
        var resume = (await h.RequestAsync(failed)) with { Model = pin };
        await h.ReopenAsync();
        await h.Scheduler.RetryAsync(failed.Id, null, resume);
        await h.ReopenAsync();
        var before = h.Runner.Requests.Count;
        var edits = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "review") return Task.FromResult(Reject);
            if (call.Request.Tools != ToolProfile.WorktreeRead)
                File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, $"edit-{++edits}.txt"), "partial");
            return Task.FromResult(Ok with { FinalText = "not a handoff" });
        };
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        var correction = Assert.Single(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "handoff-correction");
        Assert.Equal(pin, correction.Model);
        Assert.Contains(await h.Store.ListOutputAsync(correction.Id), o => o.Text.Contains("operator selected " + pin));
        var last = h.Runner.Requests.Skip(before).Last();
        Assert.Equal(("implement", ToolProfile.WorktreeRead, pin), (last.Role, last.Tools, last.Model));

        await h.ReopenAsync();
        var exhausted = (await h.Store.GetRunAsync(failed.Id))!;
        var handoff = (await h.RequestAsync(exhausted)) with { Mode = TaskRecoveryMode.Handoff };
        await h.Scheduler.RetryAsync(failed.Id, null, handoff);
        await h.ReopenAsync();
        var dispatch = h.Runner.Requests.Count;
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        var recovered = Assert.Single(h.Runner.Requests.Skip(dispatch));
        Assert.Equal(("implement", ToolProfile.WorktreeRead, pin), (recovered.Role, recovered.Tools, recovered.Model));
        Assert.Single(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "handoff-correction");
    }
}
