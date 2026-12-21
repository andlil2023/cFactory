using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopening_a_repair_proof_stop_rechecks_saved_bytes_and_claims_without_a_writer(bool reviewGap)
    {
        var workspace = new RecoveryWorkspaceProvider();
        workspace.SeedFiles["Demo.csproj"] = "<Project />"u8.ToArray();
        workspace.SeedFiles["Demo.dll"] = [1];
        await using var h = new Harness(testSuite: true, maxAttempts: 3, provider: workspace);
        var answer = h.Runner.Handler!;
        var edits = 0;
        var restored = false;
        var checks = 0;
        var ordinaryChecks = 0;
        h.PanelResponse = (name, round) => name == "acceptance" ? Acceptance(true) : name == "code-quality" && round == 1
            ? """{"summary":"boundary","findings":[{"severity":"must","file":"Cases.cs","line":1,"problem":"panel boundary","fix":"add assertion"}]}""" : Pass;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "implement") File.WriteAllText(Path.Combine(request.WorkingDirectory, "Cases.cs"),
                "namespace Demo; class Tests { public void Regression() {} } // edit " + ++edits);
            if (request.Role == "review" && !IsPanel(request) && edits > 1 && reviewGap && !restored)
                return new AgentResult(true, null, 2, 1, """
                    {"summary":"blocked","findings":[{"severity":"must","problem":"missing observation","missingExecutionEvidence":true},{"severity":"must","problem":"separate test defect"}]}
                    """);
            return await answer(call, index, ct);
        };
        h.Commands.Choose = request =>
        {
            if (request.Args.Contains("--results-directory"))
            {
                // The original task now records its own results. Only the later
                // panel edit should encounter the simulated evidence outage.
                if (edits == 1)
                {
                    ordinaryChecks++;
                    ConfiguredTestReport.Write(request, Path.Combine(request.WorkingDirectory, "Demo.dll"),
                        (AddedMethod, "ordinary row", "Passed"));
                }
                else
                {
                    checks++;
                    if (restored || reviewGap) ConfiguredTestReport.Write(request, Path.Combine(request.WorkingDirectory, "Demo.dll"),
                        (AddedMethod, restored ? "fresh row" : "first row", "Passed"));
                }
            }
            return FakeCommand.Pass();
        };
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Equal(1, ordinaryChecks);
        Assert.Equal((2, 1), (edits, checks));
        await h.ReopenAsync();
        var source = Assert.IsType<TaskRecoverySource>(await TaskRecoveryPlan.SourceAsync(h.Store, run));
        Assert.Equal("verification-evidence", (await h.Store.GetTaskCheckpointAsync(run.Id, source.Plan, source.TaskNumber, source.ExecutionId))?.FailureKind);
        restored = true;
        await h.Scheduler.RetryAsync(run.Id, "collector restored", new TaskRecoveryRequest(TaskRecoveryMode.Resume, source));
        await h.StartLoopAsync();
        await EventuallyAsync(async () => (await h.Store.GetRunAsync(run.Id))!.State is not (RunState.Queued or RunState.Running));
        run = (await h.Store.GetRunAsync(run.Id))!;
        Assert.True(run.State == RunState.Succeeded, run.FailureReason);
        Assert.Equal((2, 3), (edits, checks));
        var prompt = h.Runner.Requests.Last(r => r.Role == "review" && !IsPanel(r)).Prompt;
        Assert.Contains("panel boundary", prompt);
        Assert.Contains("fresh row", prompt);
        if (reviewGap) Assert.Contains("separate test defect", prompt);
        Assert.Equal(2, workspace.Commits.Count);
    }
}
