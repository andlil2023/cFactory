using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using Harness = CFactory.Host.Tests.FinalVerificationSchedulerTests.Harness;

namespace CFactory.Host.Tests;

public sealed class ManualTrxRepairTests
{
    [Fact]
    public async Task Nonpilot_does_not_enroll_or_expose_capture()
    {
        await using var h = new Harness(false);
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with {
            Verify = h.Repo.Verify.Select(c => c with { CaptureFinalTrx = true }).ToList() } } };
        await h.Open();
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.All((await h.Store.GetFinalVerificationEnrollmentAsync(run.Id))!, c => Assert.False(c.CaptureFinalTrx));
        Assert.All(h.Commands.Requests, c => Assert.Null(c.FinalTrxPath));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("theory-row")]
    [InlineData("moved-candidate")]
    [InlineData("superseded-execution")]
    [InlineData("timeout")]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("disabled")]
    [InlineData("silent")]
    [InlineData("disabled-moved")]
    [InlineData("missing-row")]
    public async Task Manual_retry_after_reopen_uses_its_enrolled_command_report_or_existing_text(string mode)
    {
        await using var h = new Harness(false);
        var built = Path.Combine(h.Root, "trees", "run-1", "tests", "App.Tests", "bin", "Debug", "net10.0");
        Directory.CreateDirectory(built);
        File.WriteAllText(Path.GetFullPath(Path.Combine(built, "../../..", "App.Tests.csproj")), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        var theory = mode == "theory-row";
        File.Copy((theory ? typeof(FinalCommandTrxTests) : typeof(CFactory.Contracts.BenchStartRequest)).Assembly.Location, Path.Combine(built, "App.Tests.dll"));
        h.Config = h.Config with { AutoFinalVerificationRetry = false, AutoFinalSuiteRepair = false, Repos = new() { ["r"] = h.Repo with {
            Path = Path.Combine(h.Root, "repo"),
            Verify = [new() { Name = "guard", Command = "dotnet", Args = ["test", "Guard.slnx"] },
                      new() { Name = "consumer", Command = "check", Args = ["consumer"], CaptureFinalTrx = !mode.StartsWith("disabled") }],
            TestImpact = new() { Replaces = ["guard"], TestAssemblies = ["tests/*/bin/Debug/net10.0/*.Tests.dll"] }
        } } };
        Directory.CreateDirectory(h.Repo.Path);
        await h.Open();
        const string earlier = "guard-only unrelated assertion", console = "consumer exited with an error";
        var fixture = theory ? typeof(FinalCommandTrxTests).FullName! : "Catalog";
        var method = theory ? nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence) : "Versioned_feed";
        var test = $"{fixture}.{method}";
        var display = theory ? "custom display name (mode: dtd)" : test;
        var filters = new List<string>();
        const string expected = "Expected: amber-widget", actual = "Actual: violet-widget", secret = "ignored stack content";
        h.Commands.On("dotnet test Guard.slnx", FakeCommand.Pass(earlier));
        h.Commands.On("check consumer", FakeCommand.Pass(), mode == "timeout" ? FakeCommand.Timeout(console) : FakeCommand.Fail(7, mode == "silent" ? [] : [console]), FakeCommand.Pass());
        h.Commands.OnRun = req => {
            var args = req.Args.ToList();
            if (theory && args.IndexOf("--settings") is var index && index >= 0)
            {
                filters.Add(System.Xml.Linq.XDocument.Load(args[index + 1]).Descendants("TestCaseFilter").Single().Value);
                File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "selected.trx"), $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{display}" outcome="Passed"/></Results>
                    <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001"><TestMethod className="{fixture}" name="{method}"/></UnitTest></TestDefinitions></TestRun>
                    """);
            }
            if (req.FinalTrxPath is not { } path || mode is "missing" or "silent" or "missing-row") return;
            File.WriteAllText(path, mode == "malformed" ? "incomplete" : $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{display}" outcome="Failed"><Output><ErrorInfo><Message>{expected}
                {actual}</Message><StackTrace>{secret}</StackTrace></ErrorInfo></Output></UnitTestResult>
                </Results><TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000002"><TestMethod className="Other" name="Wrong"/></UnitTest>
                <UnitTest id="00000000-0000-0000-0000-000000000001"><TestMethod className="{fixture}, App.Tests" name="{method}"/></UnitTest></TestDefinitions></TestRun>
                """);
        };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        var before = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        Assert.Equal(mode == "timeout" ? (int?)null : 7, before.Outcomes.Last().ExitCode);
        Assert.Equal(mode == "timeout" ? FinalVerificationOutcome.TimedOut : FinalVerificationOutcome.Failed, before.Outcomes.Last().Outcome);
        Assert.False(before.Completed);
        Assert.Single(h.Agents.Requests, r => r.Role == "implement");
        var requests = h.Commands.Requests.Where(c => c.FileName == "check").ToArray();
        Assert.Equal(2, requests.Length);
        Assert.Null(requests[0].FinalTrxPath); // same verify entry at task time
        Assert.Equal(!mode.StartsWith("disabled"), requests[1].FinalTrxPath is not null);
        Assert.False(File.Exists(requests[1].FinalTrxPath));
        Assert.All(h.Commands.Requests.Where(c => c.FileName == "dotnet"), c => Assert.Null(c.FinalTrxPath));
        Assert.DoesNotContain(await h.Store.ListOutputAsync(before.ExecutionId), o => o.Text.Contains(expected) || o.Text.Contains(secret));
        await h.Close();
        // Retry consults the original enrollment and database, not the current toggle or a leftover file.
        h.Config = h.Config with { Repos = new() { ["r"] = h.Repo with { Verify = h.Repo.Verify.Select(c => c with { CaptureFinalTrx = false }).ToList() } } };
        await h.Open();
        Assert.Null(await h.Store.ReadFinalCommandEvidenceAsync(before.Id, 0));
        var stored = await h.Store.ReadFinalCommandEvidenceAsync(before.Id, 1);
        Assert.Equal(theory || mode is "valid" or "moved-candidate" or "superseded-execution", stored is not null);
        if (mode is "moved-candidate" or "disabled-moved") await h.Store.SetRunCommitAsync(run.Id, "other-sha", []);
        if (mode == "missing-row")
        {
            using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(h.Root, "runs.db")}");
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM output_events WHERE execution_id=$id AND kind='verify' AND text=$text";
            cmd.Parameters.AddWithValue("$id", before.ExecutionId);
            cmd.Parameters.AddWithValue("$text", console);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        if (mode == "superseded-execution")
        {
            var next = await h.Store.AddExecutionAsync(run.Id, "final-verification", "factory", "");
            await h.Store.FinishExecutionAsync(next.Id, ExecutionState.Stopped, 0, 0, null);
        }
        const string note = "Hold the parse open, then check the first click.\nVerify the full suite.";
        await h.Scheduler.RetryAsync(run.Id, mode is "disabled" or "valid" ? note : null);
        if (mode is "moved-candidate" or "disabled-moved" or "superseded-execution" or "missing-row")
        {
            Assert.Single(await h.Store.ListTasksAsync(run.Id));
            var retry = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "retry");
            Assert.Contains("final verification only", Assert.Single(await h.Store.ListOutputAsync(retry.Id)).Text);
            return;
        }
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement") h.Workspaces.Inner.CommitSha = "candidate-after-retry";
            return Task.FromResult(new AgentResult(true, null, 1, 1, null));
        };
        await h.StartAndWait(run.Id, RunState.Succeeded);
        var prompt = Assert.Single(h.Agents.Requests, r => r.Role == "implement").Prompt;
        var start = prompt.IndexOf("<task>", StringComparison.Ordinal) + "<task>".Length;
        using var task = JsonDocument.Parse(prompt[start..prompt.IndexOf("</task>", start, StringComparison.Ordinal)]);
        var description = task.RootElement.GetProperty("description").GetString();
        if (mode is "disabled" or "valid") Assert.Contains(note, description);
        else Assert.DoesNotContain("Operator retry note:", description);
        Assert.DoesNotContain(secret, prompt);
        if (theory) Assert.Equal(["FullyQualifiedName=" + test], filters);
        if (mode == "valid" || theory)
        {
            Assert.Contains("consumer", description);
            Assert.Contains(display, description);
            Assert.Contains(expected, description);
            Assert.Contains(actual, description);
            Assert.DoesNotContain(earlier, prompt);
            Assert.Equal([test], task.RootElement.GetProperty("evidence").GetProperty("requiredTests").EnumerateArray().Select(e => e.GetString()));
        }
        else if (mode == "timeout") Assert.Contains(console, description);
        else
        {
            Assert.Contains("Failed final verification check: consumer (exit code 7)", description);
            Assert.DoesNotContain(earlier, prompt);
            if (mode != "silent") Assert.Contains(console, description);
            else Assert.Contains("no console output", description);
        }
        var after = (await h.Store.ListFinalVerificationsAsync(run.Id)).Last();
        Assert.Equal("candidate-after-retry", after.CandidateSha);
        Assert.NotEqual(before.CandidateSha, after.CandidateSha);
        Assert.True(after.Completed); // a report still saying "Failed" cannot turn a zero exit into a failure
        Assert.Null(await h.Store.ReadFinalCommandEvidenceAsync(after.Id, 1));
        var finalPaths = h.Commands.Requests.Select(r => r.FinalTrxPath).OfType<string>().ToArray();
        Assert.Equal(mode == "disabled" ? 0 : 2, finalPaths.Distinct().Count());
        Assert.All(finalPaths, p => Assert.False(File.Exists(p)));
    }
}
