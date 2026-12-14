using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using Harness = CFactory.Host.Tests.FinalVerificationSchedulerTests.Harness;

namespace CFactory.Host.Tests;

public sealed class AutomaticSuiteDispatchTests
{
    private const string Stage = "automatic-final-suite-repair";
    private const string Earlier = "Expected: earlier; Actual: unrelated";
    private static readonly string Test = typeof(FinalCommandTrxTests).FullName + "." + nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence);
    private const string Expected = "Expected: \"amber-widget\"";
    private const string Actual = "Actual:   \"violet-widget\"";
    private const string Guard = "dotnet test Guard.slnx";
    private const string Suite = "dotnet test Suite.slnx";

    private static Harness Pilot(bool structured = false)
    {
        var h = new Harness(true);
        var project = Path.Combine(h.Root, "trees", "run-1", "tests", "App.Tests");
        var built = Path.Combine(project, "bin", "Debug", "net10.0");
        Directory.CreateDirectory(built);
        File.WriteAllText(Path.Combine(project, "App.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.Copy(typeof(FinalCommandTrxTests).Assembly.Location, Path.Combine(built, "App.Tests.dll"));
        h.Config = h.Config with { AutoFinalSuiteRepair = true, Repos = new() { ["r"] = h.Repo with {
            Path = Path.Combine(h.Root, "repo"),
            Verify = [new() { Name = "guard", Command = "dotnet", Args = ["test", "Guard.slnx"] },
                      new() { Name = "consumer", Command = "dotnet", Args = ["test", "Suite.slnx"], CaptureFinalTrx = structured }],
            TestImpact = new() { Replaces = ["guard", "consumer"], TestAssemblies = ["tests/*/bin/Debug/net10.0/*.Tests.dll"] }
        } } };
        Directory.CreateDirectory(h.Repo.Path);
        return h;
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    [InlineData(true, true, "skipped")]
    [InlineData(true, false, "removed")]
    public async Task Repair_request_uses_only_failed_command_and_rechecks_original_enrollment(bool passRepair, bool structured, string? badProof)
    {
        await using var h = Pilot(structured);
        await h.Open();
        var edits = 0;
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement")
            {
                h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
                if (edits == 2 && badProof == "removed")
                    File.Copy(typeof(CFactory.Contracts.BenchStartRequest).Assembly.Location, Directory.GetFiles(h.Root, "App.Tests.dll", SearchOption.AllDirectories).Single(), true);
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1,
                call.Request.Role == "review" ? "{\"summary\":\"pass\",\"findings\":[]}" : null));
        };
        h.Commands.On(Guard, FakeCommand.Pass(Earlier), passRepair ? FakeCommand.Pass() : FakeCommand.Fail(2, "second guard failure"));
        var output = new[] { "  Failed " + Test + " [4 ms]", Expected, Actual };
        if (passRepair) output = [.. output, .. Enumerable.Repeat("progress", 101)];
        var filters = new List<string>();
        const string display = "inventory theory (widget missing)";
        h.Commands.OnRun = req =>
        {
            var args = req.Args.ToList();
            var index = args.IndexOf("--settings");
            if (index >= 0)
            {
                filters.Add(System.Xml.Linq.XDocument.Load(args[index + 1]).Descendants("TestCaseFilter").Single().Value);
                File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "selected.trx"), $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="row" testName="{Test}" outcome="{(badProof == "skipped" ? "NotExecuted" : "Passed")}"/></Results>
                    <TestDefinitions><UnitTest id="row"><TestMethod className="{typeof(FinalCommandTrxTests).FullName}" name="{nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence)}"/></UnitTest></TestDefinitions></TestRun>
                    """);
            }
            if (req.FinalTrxPath is { } path)
                File.WriteAllText(path, $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="row" testName="{display}" outcome="Failed"><Output><ErrorInfo><Message>{Expected}
                    {Actual}</Message></ErrorInfo></Output></UnitTestResult></Results>
                    <TestDefinitions><UnitTest id="row"><TestMethod className="{typeof(FinalCommandTrxTests).FullName}" name="{nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence)}"/></UnitTest></TestDefinitions></TestRun>
                    """);
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, structured ? ["quiet exit"] : output), FakeCommand.Pass());
        var run = await h.Submit();
        await h.StartAndWait(run.Id, passRepair && badProof is null ? RunState.Succeeded : RunState.Failed);
        var implementations = h.Agents.Requests.Where(r => r.Role == "implement").ToArray();
        Assert.Equal(2, implementations.Length);
        var prompt = implementations[1].Prompt;
        var start = prompt.IndexOf("<task>", StringComparison.Ordinal) + "<task>".Length;
        using var task = JsonDocument.Parse(prompt[start..prompt.IndexOf("</task>", start, StringComparison.Ordinal)]);
        var description = task.RootElement.GetProperty("description").GetString();
        Assert.Contains("consumer", description);
        Assert.Contains(structured ? display : Test, description);
        if (badProof == "removed") Assert.Empty(filters);
        else Assert.Equal(["FullyQualifiedName=" + Test], filters);
        Assert.Contains(Expected, description);
        Assert.Contains(Actual, description);
        Assert.DoesNotContain(Earlier, prompt);
        Assert.Equal([Test], task.RootElement.GetProperty("evidence").GetProperty("requiredTests").EnumerateArray().Select(e => e.GetString()));
        var invocations = await h.Store.ListFinalVerificationsAsync(run.Id);
        if (badProof is not null)
        {
            Assert.Contains(Test, (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            Assert.False(Assert.Single(invocations).Completed);
            Assert.DoesNotContain(h.Agents.Requests, r => r.Prompt.Contains("<final_verification>"));
            return;
        }
        Assert.Equal(["candidate-1", "candidate-2"], invocations.Select(i => i.CandidateSha));
        Assert.Equal(["guard", "consumer"], invocations[0].Outcomes.Select(o => o.Name));
        Assert.Equal(passRepair ? new[] { "guard", "consumer" } : ["guard"], invocations[1].Outcomes.Select(o => o.Name));
        Assert.Equal(passRepair, invocations[1].Completed);
        var panels = h.Agents.Requests.Where(r => r.Prompt.Contains("<final_verification>"));
        if (passRepair) Assert.Contains("candidate-2", Assert.Single(panels).Prompt);
        else
        {
            Assert.Empty(panels);
            var reason = (await h.Store.GetRunAsync(run.Id))!.FailureReason;
            Assert.Contains("guard", reason);
            Assert.Contains("already used", reason);
        }
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var marker = Assert.Single(executions, e => e.Stage == Stage && e.Role == "factory");
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Repair final-suite failure");
        var source = invocations[0];
        Assert.Equal(ExecutionState.Failed, executions.Single(e => e.Id == source.ExecutionId).State);
        Assert.Contains($"execution {source.ExecutionId}, invocation {source.Id}, command position 1, repair task {repair.Number}", Assert.Single(await h.Store.ListOutputAsync(marker.Id)).Text);
        if (!passRepair)
        {
            await h.Close();
            await h.Open();
            Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
            h.Workspaces.Inner.CommitSha = "candidate-3";
            h.Commands.On(Guard, FakeCommand.Fail(3, "third guard failure"));
            await h.StartAndWait(run.Id, RunState.Failed);
            var manual = Assert.Single(h.Agents.Requests, r => r.Role == "implement");
            Assert.Contains("second guard failure", manual.Prompt);
            Assert.Contains($"execution {marker.Id}", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            Assert.Contains("already used", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        }
    }

    [Fact]
    public async Task Stop_after_failed_command_before_allocation_does_not_spend_allowance()
    {
        await using var h = Pilot();
        await h.Open();
        var run = await h.Submit();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        h.Commands.On(Suite, FakeCommand.Fail(7, Actual));
        h.Workspaces.OnValidate = _ =>
        {
            if (!h.Commands.CommandLines.Contains(Suite)) return;
            reached.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("stop never reached the candidate check");
        };
        h.Start();
        try
        {
            await reached.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(await h.Scheduler.StopAsync(run.Id));
        }
        finally { release.Set(); }
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);
        Assert.Single(h.Agents.Requests, r => r.Role == "implement");
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("timeout")]
    [InlineData("dirty")]
    [InlineData("moved")]
    [InlineData("nonpilot")]
    [InlineData("no-exit-code")]
    public async Task Ineligible_failure_does_not_spend_allowance(string mode)
    {
        await using var h = Pilot();
        if (mode == "disabled") h.Config = h.Config with { AutoFinalSuiteRepair = false };
        if (mode == "nonpilot") h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { TestImpact = null } } };
        await h.Open();
        h.Commands.On(Suite, mode switch {
            "timeout" => FakeCommand.Timeout(Actual), "no-exit-code" => new FakeCommand(null, [Actual]),
            _ => FakeCommand.Fail(1, Actual) });
        if (mode == "nonpilot") h.Commands.On(Suite, FakeCommand.Pass(), FakeCommand.Fail(1, Actual));
        if (mode == "moved") h.Commands.OnRun = c => { if (FakeCommandRunner.CommandLine(c) == Suite) h.Workspaces.Inner.CommitSha = "moved-head"; };
        if (mode == "dirty") h.Commands.OnRun = c => { if (FakeCommandRunner.CommandLine(c) == Suite) h.Workspaces.Dirty = true; };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        Assert.Single(h.Agents.Requests, r => r.Role == "implement");
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        var reason = (await h.Store.GetRunAsync(run.Id))!.FailureReason;
        Assert.Contains("consumer", reason);
        if (mode == "dirty") Assert.Contains("dirty", reason);
        var verification = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        var output = await h.Store.ListOutputAsync(verification.ExecutionId);
        using var misses = JsonDocument.Parse(Assert.Single(output, o => o.Kind == "test-impact-misses").Text);
        Assert.Equal(["selected", "trimmed", "unselected"], misses.RootElement.EnumerateObject().Select(p => p.Name).Order());
    }
}
