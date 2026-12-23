using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;
using CFactory.Workspaces.Tests;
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

    private static Harness Pilot(bool structured = false, bool retry = false)
    {
        var h = new Harness(true);
        var project = Path.Combine(h.Root, "trees", "run-1", "tests", "App.Tests");
        var built = Path.Combine(project, "bin", "Debug", "net10.0");
        Directory.CreateDirectory(built);
        File.WriteAllText(Path.Combine(project, "App.Tests.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        File.Copy(typeof(FinalCommandTrxTests).Assembly.Location, Path.Combine(built, "App.Tests.dll"));
        h.Config = h.Config with { AutoFinalVerificationRetry = retry, Repos = new() { ["r"] = h.Repo with {
            Path = Path.Combine(h.Root, "repo"),
            Verify = [new() { Name = "guard", Command = "dotnet", Args = ["test", "Guard.slnx"] },
                      new() { Name = "consumer", Command = "dotnet", Args = ["test", "Suite.slnx"], CaptureFinalTrx = structured }],
            TestImpact = new() { Replaces = ["guard", "consumer"], TestAssemblies = ["tests/*/bin/Debug/net10.0/*.Tests.dll"] }
        } } };
        Directory.CreateDirectory(h.Repo.Path);
        return h;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_retry_of_pre_upgrade_failure_verifies_before_repair(bool structured)
    {
        await using var h = Pilot(structured);
        h.Config = h.Config with { AutoFinalSuiteRepair = false };
        await h.Open();
        const string name = "CFactory.Dashboard.Tests.RunDetailPageTests.Verification_start_survives_capped_log_and_resets_on_run_navigation";
        h.Commands.On(Suite, FakeCommand.Fail(1, structured ? ["quiet"] : [$"  Failed {name} [12 ms]", "Expected: 2000", "Actual:   0"]));
        h.Commands.OnRun = req =>
        {
            if (req.FinalTrxPath is { } path)
                File.WriteAllText(path, $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="custom display" outcome="Failed"><Output><ErrorInfo><Message>private diagnostic</Message></ErrorInfo></Output></UnitTestResult></Results>
                    <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001"><TestMethod className="{name[..name.LastIndexOf('.')]}" name="{name.Split('.').Last()}"/></UnitTest></TestDefinitions></TestRun>
                    """);
        };
        var run = await h.Submit();
        await h.StartAndWait(run.Id, RunState.Failed);
        var source = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        await h.Close();

        h.Config = h.Config with { AutoFinalVerificationRetry = true, AutoFinalSuiteRepair = true };
        h.Commands = new FakeCommandRunner();
        await h.Open();
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(run.Id))!.State);
        h.Workspaces.Dirty = true;
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));
        h.Workspaces.Dirty = false;
        Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        await h.Scheduler.RetryAsync(run.Id, null);
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        await h.StartAndWait(run.Id, RunState.Succeeded);
        Assert.Equal([Guard, Suite], h.Commands.CommandLines);
        Assert.DoesNotContain(h.Agents.Requests, r => r.Role == "implement");
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        var history = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal(source.Id, history[1].RetryOf);
        Assert.Equal(source.CandidateSha, history[1].CandidateSha);
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        Assert.Equal([name], Assert.Single(detail.FinalVerificationRetries).SuspectedFlakyTests);
        Assert.DoesNotContain("private diagnostic", JsonSerializer.Serialize(detail));
    }

    [Fact]
    public async Task Different_failure_repairs_only_the_retry_and_new_candidate_has_its_own_allowance()
    {
        await using var h = Pilot(retry: true);
        await h.Open();
        var edits = 0;
        h.Agents.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
            return Task.FromResult(new AgentResult(true, null, 1, 1,
                call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, "Failed First.Unstable [1 ms]", "FIRST ONLY"),
            FakeCommand.Fail(1, "Failed Second.Broken [2 ms]", "SECOND ONLY"),
            FakeCommand.Fail(1, "Failed Third.Intermittent [3 ms]"), FakeCommand.Pass());
        var run = await h.Submit();
        var terminal = await Settle(h, run.Id);
        Assert.True(terminal.State == RunState.Succeeded, terminal.FailureReason);
        var attempts = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(["candidate-1", "candidate-1", "candidate-2", "candidate-2"], attempts.Select(i => i.CandidateSha));
        Assert.Equal(attempts[0].Id, attempts[1].RetryOf);
        Assert.Equal(attempts[2].Id, attempts[3].RetryOf);
        Assert.True(attempts[3].Completed);
        var marker = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        Assert.Contains($"execution {attempts[1].ExecutionId}, invocation {attempts[1].Id}", Assert.Single(await h.Store.ListOutputAsync(marker.Id)).Text);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Repair final-suite failure");
        Assert.Contains("SECOND ONLY", repair.Description);
        Assert.DoesNotContain("FIRST ONLY", repair.Description);
        Assert.DoesNotContain("First.Unstable", repair.Evidence!.RequiredTests ?? []);
        var retries = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.FinalVerificationRetries;
        Assert.Equal(["First.Unstable"], retries[0].SuspectedFlakyTests);
        Assert.Equal(["Second.Broken"], retries[0].RetryFailures);
        Assert.Equal(["Third.Intermittent"], retries[1].SuspectedFlakyTests);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    [InlineData(true, true, "skipped")]
    [InlineData(true, false, "removed")]
    [InlineData(true, false, "namesake")]
    [InlineData(true, true, "outside-map")]
    [InlineData(true, true, "other-copy")]
    [InlineData(true, true, "no-producer")]
    [InlineData(true, true, "conflicting-storage")]
    [InlineData(true, true, "qualified-outside-map")]
    public async Task Repair_request_uses_only_failed_command_and_rechecks_original_enrollment(bool passRepair, bool structured, string? badProof)
    {
        await using var h = Pilot(structured);
        if (badProof == "namesake")
        {
            var other = Path.Combine(h.Root, "trees", "run-1", "tests", "Other.Tests");
            File.Copy(Directory.GetFiles(h.Root, "App.Tests.dll", SearchOption.AllDirectories).Single(),
                Path.Combine(Directory.CreateDirectory(Path.Combine(other, "bin", "Debug", "net10.0")).FullName, "Other.Tests.dll"));
            File.WriteAllText(Path.Combine(other, "Other.Tests.csproj"), "<Project />");
        }
        await h.Open();
        var edits = 0;
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement")
            {
                h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
                if (edits == 2 && badProof is "removed" or "namesake")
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
                if (badProof == "namesake") Assert.EndsWith("Other.Tests.dll", args[1]);
                filters.Add(System.Xml.Linq.XDocument.Load(args[index + 1]).Descendants("TestCaseFilter").Single().Value);
                File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "selected.trx"), $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{Test}" outcome="{(badProof == "skipped" ? "NotExecuted" : "Passed")}"/></Results>
                    <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001"><TestMethod className="{typeof(FinalCommandTrxTests).FullName}" name="{nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence)}"/></UnitTest></TestDefinitions></TestRun>
                    """);
            }
            if (req.FinalTrxPath is { } path)
            {
                var dll = Directory.GetFiles(h.Root, "App.Tests.dll", SearchOption.AllDirectories).Single();
                var origin = badProof switch { "outside-map" => "External.Tests.dll", "other-copy" => Path.Combine(h.Root, "other", "App.Tests.dll"), _ => dll };
                var storage = badProof == "conflicting-storage" ? "Other.Tests.dll" : origin;
                var storageAttr = badProof == "no-producer" ? "" : $"storage=\"{System.Security.SecurityElement.Escape(storage)}\"";
                var codeAttr = badProof == "no-producer" ? "" : $"codeBase=\"{System.Security.SecurityElement.Escape(origin)}\"";
                var qualifier = badProof == "qualified-outside-map" ? ", Other.Tests, Version=1.0.0.0" : "";
                File.WriteAllText(path, $"""
                    <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                    <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{display}" outcome="Failed"><Output><ErrorInfo><Message>{Expected}
                    {Actual}</Message></ErrorInfo></Output></UnitTestResult></Results>
                    <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001" {storageAttr}><TestMethod {codeAttr} className="{typeof(FinalCommandTrxTests).FullName}{qualifier}" name="{nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence)}"/></UnitTest></TestDefinitions></TestRun>
                    """);
            }
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, structured ? ["quiet exit"] : output), FakeCommand.Pass());
        var run = await h.Submit();
        var terminal = await Settle(h, run.Id);
        Assert.Equal(passRepair && badProof is null ? RunState.Succeeded : RunState.Failed, terminal.State);
        var implementations = h.Agents.Requests.Where(r => r.Role == "implement").ToArray();
        if (badProof is "outside-map" or "other-copy" or "no-producer" or "conflicting-storage" or "qualified-outside-map")
        {
            Assert.Single(implementations);
            Assert.Empty(filters);
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
            Assert.Equal(1, Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Outcomes.Last().ExitCode);
            return;
        }
        Assert.Equal(2, implementations.Length);
        var prompt = implementations[1].Prompt;
        Assert.DoesNotContain(PanelReply.Marker, prompt);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "handoff-correction");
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
        var names = task.RootElement.GetProperty("evidence").GetProperty("requiredTests").EnumerateArray().Select(e => e.GetString()).ToList();
        if (structured || !passRepair) Assert.Equal([Test], names);
        else
        {
            Assert.Contains("Failed " + Test, description);
            Assert.Empty(names); // the full excerpt already delivered this label
        }
        Assert.False(task.RootElement.GetProperty("evidence").TryGetProperty("finalSuiteRepair", out _));
        if (badProof == "namesake") Assert.Contains("App.Tests", terminal.FailureReason);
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
        if (structured)
            Assert.Equal([new RepairTestMethod("tests/App.Tests/bin/Debug/net10.0/App.Tests.dll", Test)], repair.Evidence!.FinalSuiteRepair!.RequiredPassingMethods);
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

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public async Task Same_named_outputs_cannot_exchange_method_proof(bool structured, bool switchOutput, bool initiallyDuplicated)
    {
        await using var h = Pilot(structured);
        var tree = Path.Combine(h.Root, "trees", "run-1");
        var a = Directory.GetFiles(tree, "App.Tests.dll", SearchOption.AllDirectories).Single();
        var second = Path.Combine(tree, "tests", "Second");
        var b = Path.Combine(Directory.CreateDirectory(Path.Combine(second, "bin", "Debug", "net10.0")).FullName, "App.Tests.dll");
        File.WriteAllText(Path.Combine(second, "Second.csproj"), "<Project><PropertyGroup><AssemblyName>App.Tests</AssemblyName></PropertyGroup></Project>");
        var time = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        if (initiallyDuplicated)
        {
            File.Copy(a, b);
            File.SetLastWriteTimeUtc(b, time);
        }
        File.SetLastWriteTimeUtc(a, time.AddMinutes(1));
        await h.Open();
        int edits = 0;
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement")
            {
                h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
                if (edits == 2 && switchOutput)
                {
                    if (!initiallyDuplicated) File.Copy(a, b);
                    File.SetLastWriteTimeUtc(b, time.AddMinutes(2));
                }
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        var invoked = new List<string>();
        var fixture = typeof(FinalCommandTrxTests).FullName;
        var method = nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence);
        string Report(string dll, string outcome) => $"""
            <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
            <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{Test}" outcome="{outcome}"><Output><ErrorInfo><Message>missing widget</Message></ErrorInfo></Output></UnitTestResult></Results>
            <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001"><TestMethod codeBase="{System.Security.SecurityElement.Escape(dll)}" className="{fixture}" name="{method}"/></UnitTest></TestDefinitions></TestRun>
            """;
        h.Commands.OnRun = req => {
            if (req.FinalTrxPath is { } path) File.WriteAllText(path, Report(a, edits == 1 ? "Failed" : switchOutput ? "NotExecuted" : "Passed"));
            var args = req.Args.ToList();
            var idx = args.IndexOf("--settings");
            if (idx >= 0)
            {
                Assert.Equal("FullyQualifiedName=" + Test, System.Xml.Linq.XDocument.Load(args[idx + 1]).Descendants("TestCaseFilter").Single().Value);
                invoked.Add(args[1]);
                File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "selected.trx"), Report(args[1], "Passed"));
            }
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, structured ? "quiet failure" : $"Failed {Test} [1 ms]"), FakeCommand.Pass());
        var run = await h.Submit();
        var terminal = await Settle(h, run.Id);
        Assert.Equal(structured && !switchOutput ? RunState.Succeeded : RunState.Failed, terminal.State);
        var history = await h.Store.ListFinalVerificationsAsync(run.Id);
        Assert.Equal(1, history[0].Outcomes.Last().ExitCode);
        if (!structured && initiallyDuplicated) // The console doesn't identify which duplicate supplied the failure.
        {
            Assert.Empty(invoked);
            Assert.Equal(1, edits);
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
            return;
        }
        Assert.Equal([switchOutput ? b : a], invoked);
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        if (switchOutput)
        {
            Assert.Equal("candidate-1", terminal.CommitSha);
            Assert.False(Assert.Single(history).Completed);
            Assert.DoesNotContain(h.Agents.Requests, r => r.Prompt.Contains("<final_verification>"));
        }
        else Assert.True(history[1].Completed);
        await h.Close();
        await h.Open();
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Repair final-suite failure");
        Assert.Equal([new RepairTestMethod("tests/App.Tests/bin/Debug/net10.0/App.Tests.dll", Test)], repair.Evidence!.FinalSuiteRepair!.RequiredPassingMethods);
    }

    [Theory]
    [InlineData("filename")]
    [InlineData("assembly")]
    [InlineData("two-filenames")]
    [InlineData("relative-only")]
    [InlineData("absolute-unmapped")]
    [InlineData("absolute-codebase")]
    [InlineData("absolute-storage")]
    [InlineData("sibling-codebase")]
    [InlineData("sibling-storage")]
    [InlineData("exact-codebase-folded-storage")]
    public async Task Task_glob_cannot_establish_the_TRX_producer(string mode)
    {
        await using var h = Pilot(structured: true);
        var tree = Path.Combine(h.Root, "trees", "run-1");
        var debug = Directory.GetFiles(tree, "App.Tests.dll", SearchOption.AllDirectories).Single();
        var releaseDir = Path.Combine(tree, "tests", "App.Tests", "bin", "Release", "net10.0");
        var release = Path.Combine(Directory.CreateDirectory(releaseDir).FullName, Path.GetFileName(debug));
        File.Copy(debug, release);
        // The scripted final runner uses literal path spellings: this exercises a case-sensitive
        // Windows parent without requiring the test process to change the host directory's flags.
        var sibling = Path.Combine(h.Root, "trees", "Run-1", Path.GetRelativePath(tree, debug));
        var hasMappedPath = mode is "absolute-codebase" or "exact-codebase-folded-storage";
        var finalDll = mode == "sibling-codebase" ? sibling :
            hasMappedPath || mode is "absolute-storage" or "sibling-storage" ? debug : release;
        h.Repo.Verify[1] = h.Repo.Verify[1] with { Args = ["test", finalDll] };
        await h.Open();
        var edits = 0;
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement") h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
            return Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        var basename = Path.GetFileName(finalDll);
        var code = mode switch { "assembly" => null, "absolute-codebase" or "absolute-unmapped" or "sibling-codebase" or "sibling-storage" or "exact-codebase-folded-storage" => finalDll,
            "relative-only" => Path.GetRelativePath(tree, debug), _ => basename };
        var storage = mode switch { "absolute-storage" or "sibling-codebase" => debug, "sibling-storage" => sibling,
            "exact-codebase-folded-storage" => debug.ToLowerInvariant(), "two-filenames" or "absolute-codebase" => basename, _ => null };
        static string Attr(string key, string? value) => value is null ? "" : $"{key}=\"{System.Security.SecurityElement.Escape(value)}\"";
        var selected = new List<string>();
        var finals = new List<string>();
        h.Commands.OnRun = req => {
            var args = req.Args.ToList();
            var isFinal = req.FinalTrxPath is not null;
            if (!isFinal && !args.Contains("--settings")) return;
            if (isFinal) finals.Add(args[1]); else selected.Add(args[1]);
            var outcome = isFinal && finals.Count == 1 ? "Failed" : isFinal && !hasMappedPath ? "NotExecuted" : "Passed";
            File.WriteAllText(req.FinalTrxPath ?? Path.Combine(args[args.IndexOf("--results-directory") + 1], "selected.trx"), $"""
                <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results>
                <UnitTestResult testId="00000000-0000-0000-0000-000000000001" testName="{Test}" outcome="{outcome}"><Output><ErrorInfo><Message>missing widget</Message></ErrorInfo></Output></UnitTestResult></Results>
                <TestDefinitions><UnitTest id="00000000-0000-0000-0000-000000000001" {Attr("storage", isFinal ? storage : null)}><TestMethod {Attr("codeBase", isFinal ? code : args[1])} className="{typeof(FinalCommandTrxTests).FullName}, App.Tests" name="{nameof(FinalCommandTrxTests.Unsupported_report_is_not_repair_evidence)}"/></UnitTest></TestDefinitions></TestRun>
                """);
        };
        h.Commands.On("dotnet test " + finalDll, FakeCommand.Fail(1, "quiet failure"), FakeCommand.Pass());
        var run = await h.Submit();
        var terminal = await Settle(h, run.Id);
        Assert.Equal(hasMappedPath ? RunState.Succeeded : RunState.Failed, terminal.State);
        Assert.Equal(hasMappedPath ? new[] { debug, debug } : [finalDll], finals);
        Assert.Equal(hasMappedPath ? 2 : 1, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(hasMappedPath ? new[] { debug } : [], selected);
        Assert.Equal(hasMappedPath ? 2 : 1, edits);
        Assert.Equal(hasMappedPath ? 1 : 0, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == Stage));
        var source = (await h.Store.ListFinalVerificationsAsync(run.Id)).First();
        Assert.Equal(("consumer", (int?)1), (source.Outcomes.Last().Name, source.Outcomes.Last().ExitCode));
        var evidence = await h.Store.ReadFinalCommandEvidenceAsync(source.Id, 1);
        Assert.Equal([Test], evidence!.FailedTests); // valid diagnostic evidence, but not necessarily a producer path
    }

    private static Task<Run> Settle(Harness h, long id)
    {
        var ended = new TaskCompletionSource<Run>(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Notifier.OnRunChanged = r => { if (r.Id == id && r.State is RunState.Failed or RunState.Succeeded or RunState.Stopped or RunState.ReviewFailed) ended.TrySetResult(r); };
        h.Start();
        return ended.Task.WaitAsync(h.Notifier.WaitTimeout);
    }

    [Theory]
    [InlineData(60, 270, false)]
    [InlineData(20, 1437, false)] // Exactly 1,450 characters per name, 29,299 characters of headers.
    [InlineData(20, 1437, true)]
    [InlineData(100, 30, true)]
    public async Task Deliverable_console_labels_share_the_actual_request_budget_without_losing_identities(int count, int width, bool flood)
    {
        await using var h = Pilot();
        await h.Open();
        var names = Enumerable.Range(0, count).Select(i => $"Inventory.{new string('y', width)}_{i:D2}").ToArray();
        var rows = names.Select(n => $"Failed {n} [1 ms]").ToArray();
        var transcript = flood ? rows.Concat(Enumerable.Repeat("ordinary progress", 110)).ToArray() : rows;
        var source = transcript.ToHashSet(StringComparer.Ordinal);
        h.Commands.On(Suite, FakeCommand.Fail(1, transcript), FakeCommand.Pass());
        var edits = 0;
        h.Agents.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
            return Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        var run = await h.Submit();
        Assert.Equal(RunState.Succeeded, (await Settle(h, run.Id)).State);
        var request = h.Agents.Requests.Where(r => r.Role == "implement").Last().Prompt;
        var start = request.IndexOf("<task>", StringComparison.Ordinal) + 6;
        using var task = JsonDocument.Parse(request[start..request.IndexOf("</task>", start, StringComparison.Ordinal)]);
        var active = task.RootElement;
        var excerpt = active.GetProperty("description").GetString()!.Split('\n').Where(source.Contains).ToArray();
        var required = active.GetProperty("evidence").GetProperty("requiredTests").EnumerateArray().Select(e => e.GetString()!).ToArray();
        Assert.False(active.GetProperty("evidence").TryGetProperty("finalSuiteRepair", out _));
        if (count == 20)
        {
            Assert.Equal(29299, string.Join('\n', rows).Length);
            Assert.Equal(rows, excerpt.Where(s => s.StartsWith("Failed ", StringComparison.Ordinal)));
            Assert.Empty(required);
        }
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Title == "Repair final-suite failure");
        Assert.Equal(names.Order(), repair.Evidence!.RequiredTests!.Order());
        Assert.Equal(names.Order(), FinalRunMisses.FailedTests(excerpt).Union(required).Order());
        Assert.InRange(excerpt.Length + required.Length, 1, 100);
        Assert.InRange(string.Join('\n', excerpt.Concat(required)).Length, 1, 30000);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Automatic_task_requires_one_remaining_plan_slot(int maxTasks)
    {
        await using var h = Pilot();
        h.Config = h.Config with { MaxTasks = maxTasks };
        await h.Open();
        var edits = 0;
        h.Agents.Handler = (call, _, _) => {
            if (call.Request.Role == "implement") h.Workspaces.Inner.CommitSha = $"candidate-{++edits}";
            return Task.FromResult(new AgentResult(true, null, 1, 1, call.Request.Role == "review" ? """{"summary":"pass","findings":[]}""" : null));
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, Actual), FakeCommand.Pass());
        var run = await h.Submit();
        var settled = await Settle(h, run.Id);
        Assert.Equal(maxTasks == 1 ? RunState.Failed : RunState.Succeeded, settled.State);
        Assert.Equal(maxTasks, edits);
        Assert.Equal(maxTasks, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(maxTasks - 1, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == Stage));
        if (maxTasks == 1)
        {
            Assert.Contains("consumer", settled.FailureReason);
            Assert.Contains("maxTasks", settled.FailureReason);
        }
    }

    [Theory]
    [InlineData(1, 32000)]
    [InlineData(70, 550)]
    [InlineData(101, 12)]
    public async Task Unrepresentable_failed_labels_never_reach_a_worker_or_spend_the_allowance(int count, int width)
    {
        await using var h = Pilot();
        await h.Open();
        var rows = Enumerable.Range(0, count).Select(i => $"Failed Inventory.{new string('x', width)}_{i} [1 ms]").ToArray();
        h.Commands.On(Suite, FakeCommand.Fail(1, rows));
        var run = await h.Submit();
        var terminal = await Settle(h, run.Id);
        Assert.Equal(1, h.Agents.Requests.Count(r => r.Role == "implement"));
        Assert.Equal(RunState.Failed, terminal.State);
        Assert.Contains("consumer", terminal.FailureReason);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        Assert.Equal(1, Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Outcomes.Last().ExitCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reopened_automatic_repair_is_bound_to_the_failed_git_parent(bool moveBranch)
    {
        using var repo = new TempRepo("catalog.txt");
        await using var h = new Harness(false);
        var project = Path.Combine(repo.Path, "App.Tests");
        var dll = Path.Combine(Directory.CreateDirectory(Path.Combine(project, "bin")).FullName, "App.Tests.dll");
        File.WriteAllText(Path.Combine(project, "App.Tests.csproj"), "<Project />");
        File.Copy(typeof(CFactory.Contracts.BenchStartRequest).Assembly.Location, dll);
        repo.Git("add", "-f", "App.Tests");
        repo.Git("commit", "-m", "add local fixture");
        repo.Git("remote", "add", "origin", repo.Path);
        h.Config = h.Config with { AutoFinalVerificationRetry = false, AutoFinalSuiteRepair = true, Repos = new() { ["r"] = h.Repo with {
            Path = repo.Path, BaseBranch = "main", Verify = [new() { Name = "consumer", Command = "dotnet", Args = ["test", "Suite.slnx"] }],
            TestImpact = new() { Replaces = ["consumer"], TestAssemblies = ["App.Tests/bin/*.Tests.dll"] }
        } } };
        await h.Open(new GitWorkspaceProvider());
        var dispatched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var edits = 0;
        h.Agents.Handler = async (call, _, ct) =>
        {
            if (call.Request.Role == "implement")
            {
                if (++edits == 2) { dispatched.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
                File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, "catalog.txt"), "failed candidate");
            }
            return new AgentResult(true, null, 1, 1, null);
        };
        h.Commands.On(Suite, FakeCommand.Fail(1, Actual), FakeCommand.Pass());
        var run = await h.Submit();
        var settled = Settle(h, run.Id);
        if (await Task.WhenAny(dispatched.Task, settled) == settled) Assert.Fail((await settled).FailureReason ?? "no repair dispatched");
        await dispatched.Task;
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        Assert.Equal(RunState.Stopped, (await settled).State);
        var source = Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).CandidateSha;
        var path = (await h.Store.GetRunAsync(run.Id))!.WorktreePath!;
        Assert.Equal(source, TempRepo.Run(path, "rev-parse", "HEAD"));
        await h.Close();
        if (moveBranch) TempRepo.Run(path, "commit", "--allow-empty", "-m", "external movement while stopped");
        var beforeRetry = TempRepo.Run(path, "rev-parse", "HEAD");
        await h.Open(new GitWorkspaceProvider());
        h.Agents.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") File.WriteAllText(Path.Combine(path, "catalog.txt"), "repair");
            return Task.FromResult(new AgentResult(true, null, 1, 1, null));
        };
        Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
        var result = await Settle(h, run.Id);
        Assert.Equal(moveBranch ? RunState.Failed : RunState.Succeeded, result.State);
        Assert.Equal(moveBranch ? 0 : 1, h.Agents.Requests.Count(r => r.Role == "implement"));
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == Stage);
        if (moveBranch)
        {
            Assert.Equal(beforeRetry, TempRepo.Run(path, "rev-parse", "HEAD"));
            Assert.Contains("parent", result.FailureReason);
            Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        else
        {
            Assert.Equal(source, TempRepo.Run(path, "rev-parse", "HEAD^"));
            Assert.True((await h.Store.ListFinalVerificationsAsync(run.Id)).Last().Completed);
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
