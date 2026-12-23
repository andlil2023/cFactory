using System.Text.Json;
using System.Xml.Linq;
using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

public sealed class TaskGoalGateTests
{
    private const string Project = "tests/Proof/Proof.csproj";
    private const string Assembly = "tests/Proof/bin/Proof.dll";
    private const string Source = "tests/Proof/Fixture.cs";
    private const string Method = "Proof.Fixture.Save";
    private const string RequiredRow = "Save(actual: 4)";
    private const string OtherRow = "Save(actual: 8)";
    private const string MissingAssertion = "Assert the persisted value, not just that Save returns.";

    [Fact]
    public async Task Current_selected_checks_gate_review_and_green_is_not_approval() =>
        await ExerciseAsync(new InMemoryRunStore());

    public static async Task<long> ExerciseAsync(IRunStore store, IRunNotifier? observer = null)
    {
        using var root = new DisposableDirectory();
        var run = (await store.AddRunAsync("text", "save", PbiSnapshot.Create("save must persist the actual value"), "r"))
            with { FinalVerificationEnrolled = true };
        await store.AddTasksAsync(run.Id, 1, [Draft()]);
        var task = Assert.Single(await store.ListTasksAsync(run.Id));
        var context = Context(run, task, root.Path);
        var spec = await store.AddExecutionAsync(run.Id, "investigate", "investigate", "script");
        await store.FinishExecutionAsync(spec.Id, ExecutionState.Succeeded, 0, 0, null);
        context.Specification = context.Specification! with { ExecutionId = spec.Id };
        await store.AddSpecificationAsync(run.Id, context.Specification);
        await store.SetTaskStateAsync(run.Id, task.Number, TaskState.Running);
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [[Source]] };
        var file = Path.Combine(root.Path, Source);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(Path.Combine(root.Path, Project), "<Project/>");
        workspace.VerificationIdentity = workspace.SnapshotIdentity = () => File.ReadAllText(file);
        var stages = new List<string>();
        var commands = new FakeCommandRunner();
        commands.Choose = request =>
        {
            var build = request.Args[0] == "build";
            stages.Add(build ? "build" : "selected");
            var candidate = File.ReadAllText(file);
            if (build && candidate == "compile error") return FakeCommand.Fail(1,
                $"{file}(8,12): error CS0136: A local or parameter named 'saved' cannot be declared in this scope because that name is used in an enclosing local scope");
            if (build)
            {
                CompileFixture(root.Path, Assembly, "Proof", candidate);
                return FakeCommand.Pass();
            }
            Assert.Matches("FullyQualifiedName[=~]Proof\\.Fixture", File.ReadAllText(Arg(request, "--settings")));
            var failed = candidate.Contains("assertion fails");
            WriteReport(request, Path.Combine(root.Path, Assembly), (Method, RequiredRow, failed ? "Failed" : "Passed"));
            return failed ? FakeCommand.Fail(1, $"  Failed {Method} [1 ms]", "  Error Message:",
                "   Assert.Equal() Failure: Values differ", "Expected: 4", "Actual: 0", "  Stack Trace:",
                $"   at {Method}() in {file}:line 10") : FakeCommand.Pass();
        };
        var agents = new FakeAgentRunner();
        string? blocker = null;
        agents.Handler = (call, index, _) =>
        {
            var prompt = call.Request.Prompt;
            Assert.Equal(1, prompt.Split(ObservableProofGuidance.TaskCheck).Length - 1);
            Assert.Contains("which assertion would fail?", prompt);
            Assert.Contains("After edits recheck earlier obligations", prompt);
            Assert.Empty(workspace.CommitMessages);
            if (call.Request.Role == "review")
            {
                stages.Add("review");
                Assert.Contains("execution evidence, not proof of AC coverage", prompt);
                Assert.Contains(RequiredRow, prompt);
                if (File.ReadAllText(file).Contains("Check(saved == 4)"))
                    return Task.FromResult(Answer("""{"summary":"inspected the discriminating assertion","findings":[]}"""));
                Assert.Contains("Check(true)", File.ReadAllText(file));
                return Task.FromResult(Answer(JsonSerializer.Serialize(new
                {
                    summary = "Passing test does not prove persistence",
                    findings = new[] { new { severity = "must", criterion = "AC1", problem = MissingAssertion, fix = MissingAssertion,
                        criterionEvidence = new { kind = "test-gap", trigger = "Save 4", failure = "a constant assertion passes even if storage is wrong",
                            inspection = new { result = "gap-found", inspectedTests = new[] { Method }, missing = MissingAssertion } } } }
                })));
            }
            stages.Add("implement");
            Assert.Contains("<task_completion_goals>", prompt);
            Assert.Contains("AC1", prompt);
            Assert.Contains("AC2", prompt);
            Assert.Contains("Preserve the saved format", prompt);
            Assert.Contains("inspection only", prompt);
            Assert.Contains(Project, prompt);
            Assert.DoesNotContain("unowned goal", GoalBlock(prompt));
            if (index == 1)
            {
                Assert.Contains("CS0136", prompt);
                Assert.Contains("Fixture.cs(8,12)", prompt);
                Assert.Contains("saved", prompt);
                Assert.Contains("enclosing scope", prompt);
                Assert.Contains("1 further verification repairs", prompt);
                Assert.DoesNotContain("historical only): unknown", prompt);
            }
            if (index == 2)
            {
                Assert.Contains("Selected test failed", prompt);
                Assert.Contains("Assert.Equal()", prompt);
                Assert.Contains("Expected: 4", prompt);
                Assert.Contains("Actual: 0", prompt);
                Assert.Contains("Fixture.cs:line 10", prompt);
                Assert.DoesNotContain("CS0136", prompt);
            }
            if (index == 4)
            {
                Assert.Contains(MissingAssertion, prompt);
                Assert.Contains("Remaining actions: Resolve the open findings", prompt);
                Assert.DoesNotContain("historical only): unknown", prompt);
                Assert.DoesNotContain("Problem: " + MissingAssertion, prompt);
                Assert.DoesNotContain("<required_tests>", prompt);
                using var goals = JsonDocument.Parse(GoalBlock(prompt));
                blocker = Assert.Single(goals.RootElement.GetProperty("currentReview").EnumerateArray()).GetProperty("id").GetString();
                Assert.Contains(blocker!, prompt.Split("<task_review_checklist>")[1]);
            }
            File.WriteAllText(file, index switch
            {
                0 => "compile error",
                1 => Fixture("Check(false); // assertion fails"),
                2 => Fixture("Check(true); // green but inadequate"),
                4 => Fixture("Check(saved == 4);"),
                _ => throw new InvalidOperationException($"Unexpected implementation request {index}")
            });
            return Task.FromResult(Answer(index == 4 ? JsonSerializer.Serialize(new
            {
                dispositions = new[] { new { id = blocker, status = "addressed", change = "Assert persisted actual value", reference = Method } }
            }) : "Done; tests pass"));
        };
        var build = new VerifyCommand { Name = "build", Command = "dotnet", Args = ["build"] };
        var test = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test"] };
        var checks = new IAttemptCheck[] { new NoChangesCheck(workspace, store), new VerifyCommandCheck(build, commands),
            new TestImpactCheck(test, new TestImpactConfig { TestAssemblies = [Assembly] }, workspace, commands),
            new ReviewCheck(store, workspace, [build, test]) };
        var runner = new StepRunner(store, agents, workspace, new() { MaxAttempts = 2, MaxVerifyRepairs = 2 },
            action => observer is null ? Task.CompletedTask : action(observer));

        Assert.Null(await runner.RunAgentStepAsync(new ImplementStep(checks), context, default));
        Assert.Equal(["implement", "build", "implement", "build", "selected", "implement", "build", "selected", "review",
            "implement", "build", "selected", "review"], stages);
        Assert.Equal([false, true], (await store.ListReviewsAsync(run.Id)).Select(r => r.Approved));
        Assert.Equal(["exit-code", "exit-code", "review-rejected"],
            (await store.ListFeedbackAsync(run.Id, "implement", task.Number)).Select(f => f.Feedback.Reason));
        Assert.True((await new CommitStep(store, workspace).ExecuteAsync(context, (_, _) => Task.CompletedTask, default)).Success);
        Assert.Single(workspace.CommitMessages);
        return run.Id;
    }

    [Theory]
    [InlineData("filtered", "impact", null)]
    [InlineData("impact", "filtered", null)]
    [InlineData("impact", null, null)]
    [InlineData("full", null, null)]
    [InlineData("truncated", null, null)]
    [InlineData("full", "impact", null)]
    [InlineData("filtered", null, "missing-required-result")]
    [InlineData("partial", null, "missing-required-result")]
    [InlineData("partial", "other-framework", "missing-required-result")]
    [InlineData("partial", "other-project", "missing-required-result")]
    [InlineData("partial", "rebuilt", "missing-required-result")]
    [InlineData("skip", "impact", "missing-required-result")]
    [InlineData("duplicate", "impact", "missing-required-result")]
    [InlineData("impact", "failed-row", "failed-test-result")]
    [InlineData("impact", "failed-command", "exit-code")]
    [InlineData("full", "wrong-impact-dll", "untrusted")]
    [InlineData("impact", "no-report", "untrusted")]
    public async Task Fixture_inventory_combines_only_compatible_current_results(string first, string? second, string? reason)
    {
        using var root = new DisposableDirectory();
        const string fixture = """
            namespace Proof { public class Fixture {
                [Xunit.Fact] public void Save() {}
                [Xunit.Fact] public void Retry() {}
            } }
            """;
        const string workflow = "Proof.Workflow.Verify";
        const string retry = "Proof.Fixture.Retry";
        const string code = fixture + """
            namespace Xunit { public class FactAttribute : System.Attribute {} }
            namespace Proof { public class Workflow { [Xunit.Fact] public void Verify() {} } }
            """;
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "save", PbiSnapshot.Create("save"), "r");
        await store.AddTasksAsync(run.Id, 1, [Draft() with { Evidence = new("AC1", "save", "persist") { FixtureFiles = [Source] } }]);
        var context = Context(run with { FinalVerificationEnrolled = true }, Assert.Single(await store.ListTasksAsync(run.Id)), root.Path);
        var workspace = new FakeWorkspaceProvider { VerificationIdentity = () => "current" };
        var dll = Path.GetFullPath(Assembly, root.Path);
        var other = Path.GetFullPath(second == "other-project" ? "other/bin/Proof.dll" : "tests/Proof/bin/net9.0/Proof.dll", root.Path);
        string[] scopes = second is null ? [first] : [first, second];
        var pending = new Queue<string>(scopes);
        var commands = new FakeCommandRunner();
        commands.Choose = request =>
        {
            if (request.Args[0] == "build")
            {
                CompileFixture(root.Path, Assembly, "Proof", code);
                File.WriteAllText(Path.Combine(root.Path, Project), "<Project/>");
                File.WriteAllText(Path.Combine(root.Path, Source), fixture);
                return FakeCommand.Pass();
            }
            var scope = pending.Dequeue();
            if (scope is "impact" or "wrong-impact-dll")
            {
                Assert.Equal(dll, request.Args[1]);
                Assert.Contains("--settings", request.Args);
                var settings = File.ReadAllText(Arg(request, "--settings"));
                Assert.Contains("Proof.Fixture", settings);
                Assert.DoesNotContain("Workflow", settings);
                WriteReport(request, scope == "impact" ? dll : other, (Method, Method, "Passed"), (retry, retry, "Passed"));
            }
            else if (scope is "filtered" or "failed-command")
            {
                Assert.Equal("FullyQualifiedName=" + workflow, Arg(request, "--filter"));
                WriteReport(request, dll, (workflow, workflow, "Passed"));
                if (scope == "failed-command") return FakeCommand.Fail(1, "command failed");
            }
            else if (scope is "other-framework" or "other-project" or "rebuilt")
            {
                var output = scope == "rebuilt" ? dll : other;
                CompileFixture(root.Path, output, "Proof", code + " class Rebuilt {}");
                if (scope == "other-project") File.WriteAllText(Path.Combine(root.Path, "other/Proof.csproj"), "<Project/>");
                WriteReport(request, output, (retry, retry, "Passed"));
            }
            else if (scope == "truncated")
            {
                WriteReport(request, dll, (retry, retry, "Passed"));
                var path = Directory.GetFiles(Arg(request, "--results-directory"), "*.trx").Single();
                var report = XDocument.Load(path);
                var truncated = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt"));
                XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
                foreach (var definition in truncated.Root!.Element(ns + "TestDefinitions")!.Elements())
                {
                    var testMethod = definition.Element(ns + "TestMethod")!;
                    testMethod.SetAttributeValue("className", "Proof.Fixture");
                    testMethod.SetAttributeValue("name", "Save");
                    testMethod.SetAttributeValue("codeBase", dll);
                }
                report.Root!.Element(ns + "Results")!.Add(truncated.Root.Element(ns + "Results")!.Elements());
                report.Root.Element(ns + "TestDefinitions")!.Add(truncated.Root.Element(ns + "TestDefinitions")!.Elements());
                report.Save(path);
            }
            else if (scope == "full") WriteReport(request, dll, (Method, Method, "Passed"), (retry, retry, "Passed"));
            else if (scope == "duplicate") WriteReport(request, dll, (Method, Method, "Passed"), (Method, Method, "Passed"));
            else if (scope != "no-report") WriteReport(request, dll, (Method, Method, scope switch
                { "skip" => "NotExecuted", "failed-row" => "Failed", "partial" => "Passed", _ => throw new InvalidOperationException(scope) }));
            return FakeCommand.Pass();
        };
        var build = new VerifyCommand { Name = "build", Command = "dotnet", Args = ["build"] };
        var test = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", Project] };
        var filtered = test with { Name = "workflow", Args = ["test", Project, "--filter", "FullyQualifiedName=" + workflow] };
        var impact = new TestImpactCheck(test, new TestImpactConfig { TestAssemblies = [Assembly] }, workspace, commands);
        var checks = new List<IAttemptCheck> { new NoChangesCheck(workspace, store), new VerifyCommandCheck(build, commands) };
        foreach (var scope in scopes)
            checks.Add(scope switch
            {
                "impact" or "wrong-impact-dll" => impact,
                "filtered" or "failed-command" => new VerifyCommandCheck(filtered, commands),
                _ => new VerifyCommandCheck(test with { Name = scope }, commands)
            });
        checks.Add(new ReviewCheck(store, workspace, [build, test]));
        var agents = new FakeAgentRunner();
        agents.Script(Answer("done"), Answer("""{"summary":"inspected fixture","findings":[]}"""));
        var runner = new StepRunner(store, agents, workspace, new() { MaxAttempts = 1, MaxVerifyRepairs = 0 }, _ => Task.CompletedTask);
        context.TaskTestEvidence.Add(new("old", "previous pass", [], [new(retry, retry, SelectedTestOutcome.Passed) { Project = Project, CodeBase = dll }]));
        var failure = await runner.RunAgentStepAsync(new ImplementStep(checks), context, default);
        Assert.Empty(pending);
        if (reason == "untrusted") Assert.True(failure?.UntrustedTestResults);
        else if (reason is null) Assert.Null(failure);
        else Assert.Equal(reason, failure?.Rejection?.Reason);
        Assert.Equal(reason is null ? ["implement", "review"] : new[] { "implement" }, agents.Requests.Select(r => r.Role));
        Assert.Empty(workspace.CommitMessages);
    }

    [Theory]
    [InlineData("matching-existing-row", null)]
    [InlineData("wrong-project", "missing-required-result")]
    [InlineData("other-row", "missing-required-result")]
    [InlineData("filtered-pilot", "missing-required-result")]
    [InlineData("skip", "missing-required-result")]
    [InlineData("empty", "missing-required-result")]
    [InlineData("unavailable", "check-unavailable")]
    [InlineData("changed", "candidate-unavailable")]
    [InlineData("no-identity", "candidate-unavailable")]
    [InlineData("timeout", "timeout")]
    public async Task Named_execution_does_not_accept_other_or_stale_evidence(string scenario, string? reason)
    {
        using var root = new DisposableDirectory();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "save", PbiSnapshot.Create("save"), "r");
        await store.AddTasksAsync(run.Id, 1, [Draft()]);
        var context = Context(run with { FinalVerificationEnrolled = scenario == "filtered-pilot" },
            Assert.Single(await store.ListTasksAsync(run.Id)), root.Path);
        foreach (var project in new[] { Project, "other/Proof.csproj" })
        {
            var absolute = Path.Combine(root.Path, project);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
            File.WriteAllText(absolute, "<Project/>");
        }
        var dll = Path.Combine(root.Path, scenario == "wrong-project" ? "other/bin/Proof.dll" : Assembly);
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllText(dll, "synthetic producer locator");
        string? candidate = scenario == "no-identity" ? null : "first";
        var workspace = new FakeWorkspaceProvider { VerificationIdentity = () => candidate };
        var commands = new FakeCommandRunner();
        commands.Choose = request =>
        {
            if (scenario == "unavailable") return FakeCommand.Pass();
            Assert.Contains("FullyQualifiedName=" + Method, request.Args);
            if (scenario == "timeout") return FakeCommand.Timeout("test stopped reporting");
            if (scenario == "changed") candidate = "second";
            if (scenario == "empty") WriteReport(request, dll);
            else WriteReport(request, dll, (Method, scenario is "other-row" or "filtered-pilot" ? OtherRow : RequiredRow,
                scenario == "skip" ? "NotExecuted" : "Passed"));
            return FakeCommand.Pass();
        };
        var agents = new FakeAgentRunner();
        agents.Script(Answer("done"), Answer("""{"summary":"Existing fixture assertion is adequate","findings":[]}"""));
        var verify = scenario == "unavailable" ? new VerifyCommand { Name = "build", Command = "whatever" } :
            new VerifyCommand { Name = "tests", Command = "dotnet", Args = ["test", "Proof.slnx", "--filter", "FullyQualifiedName=" + Method] };
        IAttemptCheck tests = scenario == "filtered-pilot" ? new TestImpactCheck(verify,
            new TestImpactConfig { TestAssemblies = [Assembly] }, workspace, commands) : new VerifyCommandCheck(verify, commands);
        var step = new ImplementStep([new NoChangesCheck(workspace, store), tests, new ReviewCheck(store, workspace, [verify])]);
        var runner = new StepRunner(store, agents, workspace, new() { MaxAttempts = 1, MaxVerifyRepairs = 0 }, _ => Task.CompletedTask);
        // Pretend a tool/older pass supplied green rows. The runner must discard them rather than use them as proof.
        context.TaskTestEvidence.Add(new("quick check", "exploratory", [], [new(Method, RequiredRow, SelectedTestOutcome.Passed) { Project = Project }]));
        var failure = await runner.RunAgentStepAsync(step, context, default);
        Assert.Equal(reason, failure?.Rejection?.Reason);
        Assert.Empty(workspace.CommitMessages);
        if (reason is null)
        {
            Assert.Null(failure);
            Assert.Equal(["implement", "review"], agents.Requests.Select(r => r.Role));
            Assert.True(Assert.Single(await store.ListReviewsAsync(run.Id)).Approved);
            Assert.Single(commands.Requests);
            candidate = "edit after approval";
            Assert.False((await new CommitStep(store, workspace).ExecuteAsync(context, (_, _) => Task.CompletedTask, default)).Success);
            Assert.Empty(workspace.CommitMessages);
        }
        else
        {
            Assert.Single(agents.Requests);
            Assert.Empty(await store.ListReviewsAsync(run.Id));
            if (scenario is "other-row" or "filtered-pilot" or "unavailable")
            {
                var diagnostic = Assert.IsType<string>(failure!.Rejection!.ExecutionDiagnostic);
                Assert.DoesNotContain("quick check", diagnostic);
                Assert.DoesNotContain(RequiredRow + " — Passed", diagnostic);
                Assert.Contains(scenario == "unavailable" ? "reporting capability unavailable" : "exact-case mismatch", diagnostic);
                if (scenario == "filtered-pilot")
                {
                    Assert.Contains("configured filter FullyQualifiedName=" + Method, diagnostic);
                    Assert.DoesNotContain("impact selection", diagnostic);
                }
            }
        }
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task Premature_no_edit_handoff_can_retry_but_structured_edit_denial_does_not(bool denied, int dispatches)
    {
        using var root = new DisposableDirectory();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "save", PbiSnapshot.Create("save"), "r");
        await store.AddTasksAsync(run.Id, 1, [Draft()]);
        var context = Context(run, Assert.Single(await store.ListTasksAsync(run.Id)), root.Path);
        var workspaces = new FakeWorkspaceProvider { ChangedFiles = [[]] };
        var agents = new FakeAgentRunner();
        agents.Handler = async (call, index, _) =>
        {
            if (index == 1) Assert.Contains("Assigned goals remain unproved", call.Request.Prompt);
            if (denied) await call.OnOutput(new AgentOutput("error", "synthetic observation") { ToolOutcome = WorkspaceToolOutcome.EditDenied });
            // Exactly the same prose cannot turn lack of work into an evidenced impediment.
            return Answer("Blocked: edit permission denied.");
        };
        var command = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test"] };
        var commands = new FakeCommandRunner();
        var step = new ImplementStep([new NoChangesCheck(workspaces, store), new VerifyCommandCheck(command, commands),
            new ReviewCheck(store, workspaces, [command])]);
        var runner = new StepRunner(store, agents, workspaces, new() { MaxAttempts = 2 }, _ => Task.CompletedTask);
        var failure = await runner.RunAgentStepAsync(step, context, default);
        Assert.Equal(denied ? NoChangesCheck.EditDeniedReason : "no-changes", failure?.Rejection?.Reason);
        Assert.Equal(dispatches, agents.Requests.Count);
        Assert.Empty(commands.Requests);
        Assert.Empty(await store.ListReviewsAsync(run.Id));
        Assert.Equal(dispatches, (await store.ListFeedbackAsync(run.Id, "implement", context.TaskNumber)).Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configured_task_capture_exposes_new_theory_rows_without_preplanned_names(bool capture)
    {
        using var root = new DisposableDirectory();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "save", PbiSnapshot.Create("save"), "r", root.Path);
        // Use a review-only criterion so automatic observation for test criteria does not
        // mask the effect of the capture option being exercised here.
        await store.AddTasksAsync(run.Id, 1, [Draft() with { Criteria = ["AC2"], Evidence = null }]);
        var context = Context(run, Assert.Single(await store.ListTasksAsync(run.Id)), root.Path);
        var config = new FactoryConfig { Repos = new() { ["r"] = new() { Path = root.Path, CaptureTaskTestResults = capture } } };
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [[Source]] };
        var dll = Path.Combine(root.Path, Assembly);
        Directory.CreateDirectory(Path.GetDirectoryName(dll)!);
        File.WriteAllText(Path.Combine(root.Path, Project), "<Project/>");
        File.WriteAllText(dll, "candidate");
        var commands = new FakeCommandRunner
        {
            Choose = request =>
            {
                Assert.Equal(capture, request.Args.Contains("--results-directory"));
                if (capture) WriteReport(request, dll, (Method, RequiredRow, "Passed"), (Method, OtherRow, "Passed"));
                return FakeCommand.Pass();
            }
        };
        var agents = new FakeAgentRunner();
        agents.Handler = async (call, _, ct) =>
        {
            if (call.Request.Role != "review") return Answer("done");
            Assert.Contains("Never use kind=execution", call.Request.Prompt);
            var lookup = call.Request.ReadTestResults!;
            using var result = JsonDocument.Parse(await lookup(Method, 0, ct));
            Assert.Equal(capture ? "observed" : "unavailable", result.RootElement.GetProperty("status").GetString());
            Assert.Equal(capture ? 2 : 0, result.RootElement.GetProperty("totalMatches").GetInt32());
            return Answer("""{"summary":"inspected","findings":[]}""");
        };
        var verify = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", "Proof.slnx"] };
        var step = new TaskLoopStep(new ImplementStep([new NoChangesCheck(workspace, store),
            new VerifyCommandCheck(verify, commands), new ReviewCheck(store, workspace, [verify])]), new CommitStep(store, workspace));
        var end = await new StepRunner(store, agents, workspace, config, _ => Task.CompletedTask).RunAsync(step, context, default);
        Assert.Null(end);
        Assert.Equal(["implement", "review"], agents.Requests.Select(r => r.Role));
        Assert.Single(workspace.CommitMessages);
    }

    [Theory]
    [InlineData("duplicate-file")]
    [InlineData("display")]
    [InlineData("test-id")]
    [InlineData("execution-id")]
    [InlineData("distinct-producers")]
    public async Task Configured_reports_reject_cross_file_duplicates_but_allow_distinct_producers(string scenario)
    {
        using var root = new DisposableDirectory();
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "save", PbiSnapshot.Create("save"), "r", root.Path);
        await store.AddTasksAsync(run.Id, 1, [Draft()]);
        var context = Context(run, Assert.Single(await store.ListTasksAsync(run.Id)), root.Path);
        using var reports = TaskCommandReport.Create();
        var binary = Path.Combine(root.Path, Assembly);
        var otherBinary = scenario == "distinct-producers" ? Path.Combine(root.Path, "other", "Proof.dll") : binary;
        var id = Guid.NewGuid();
        var execution = Guid.NewGuid();
        void Write(string file, string producer, string display, Guid testId, Guid executionId)
        {
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            new XElement(ns + "TestRun",
                new XElement(ns + "Results", new XElement(ns + "UnitTestResult",
                    new XAttribute("testId", testId), new XAttribute("executionId", executionId),
                    new XAttribute("testName", display), new XAttribute("outcome", "Passed"))),
                new XElement(ns + "TestDefinitions", new XElement(ns + "UnitTest", new XAttribute("id", testId),
                    new XElement(ns + "Execution", new XAttribute("id", executionId)),
                    new XElement(ns + "TestMethod", new XAttribute("codeBase", producer),
                        new XAttribute("className", "Proof.Fixture"), new XAttribute("name", "Save")))))
                .Save(Path.Combine(reports.Path, file));
        }
        Write("first.trx", binary, "first", id, execution);
        if (scenario == "duplicate-file") File.Copy(Path.Combine(reports.Path, "first.trx"), Path.Combine(reports.Path, "second.trx"));
        else Write("second.trx", otherBinary, scenario is "display" or "distinct-producers" ? "first" : "second",
            scenario is "test-id" or "distinct-producers" ? id : Guid.NewGuid(),
            scenario is "execution-id" or "distinct-producers" ? execution : Guid.NewGuid());

        if (scenario == "distinct-producers") Assert.Equal(2, reports.ReadFinal(context, "test").Results.Count);
        else
        {
            var error = Assert.Throws<StepFailedException>(() => reports.ReadFinal(context, "test"));
            Assert.True(error.UntrustedTestResults);
            Assert.Contains("duplicate", error.ReportProblem);
            Assert.Null(reports.FailureExcerpt(context, "test"));
        }
    }

    private static TaskDraft Draft() => new("Save", "", ["AC1", "AC2"], [], Evidence: new("AC1", "Save 4", "Persisted value is 4")
    {
        RequiredCases = [new(Project, Method, RequiredRow)]
    });

    private static RunContext Context(Run run, PlanTask task, string root) => new(run, root)
    {
        TaskNumber = task.Number, Workspace = new(root, root, "task-branch", root, "gitdir:fake"),
        Scope = new(task, 1, 2, [task], null),
        Specification = new(7, SpecificationOutcome.Clear, "scope", [new("AC1", "Persist the value", "PBI", CriterionCheck.Test, "Assert storage"),
            new("AC2", "Preserve the saved format", "PBI", CriterionCheck.Review, "inspection only"),
            new("AC3", "unowned goal", "PBI", CriterionCheck.Manual, "observe wall time")], [], [])
    };

    private static AgentResult Answer(string text) => new(true, null, 0, 0, text);
    private static string GoalBlock(string prompt) => prompt.Split("<task_completion_goals>")[1].Split("</task_completion_goals>")[0];
    private static string Arg(CommandRequest command, string name) => command.Args[command.Args.ToList().IndexOf(name) + 1];
    private static string Fixture(string assertion) => """
        namespace Xunit { public class FactAttribute : System.Attribute {} }
        namespace Proof {
            public class Fixture {
                [Xunit.Fact] public void Save() {
                    var saved = 4;
        """ + "\n" + assertion + "\n" + """
                }
                private static void Check(bool value) { if (!value) throw new System.Exception(); }
            }
        }
        """;

    internal static void CompileFixture(string root, string binary, string name, string source)
    {
        var path = Path.Combine(root, binary);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var image = FixtureCompiler.Compile(name, source, true).Image;
        using var output = File.Create(path);
        image.CopyTo(output);
    }

    internal static void WriteReport(CommandRequest command, string binary, params (string Method, string Case, string Outcome)[] rows) =>
        ConfiguredTestReport.Write(command, binary, rows);

    private sealed class DisposableDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("cf-task-goals-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}

public static class ConfiguredTestReport
{
    public static void Write(CommandRequest command, string binary, params (string Method, string Case, string Outcome)[] rows)
    {
        XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
        static string Id(int i) => $"00000000-0000-0000-0000-{i + 1:x12}";
        var report = new XElement(ns + "TestRun",
            new XElement(ns + "Results", rows.Select((r, i) => new XElement(ns + "UnitTestResult",
                new XAttribute("testId", Id(i)), new XAttribute("testName", r.Case), new XAttribute("outcome", r.Outcome)))),
            new XElement(ns + "TestDefinitions", rows.Select((r, i) => new XElement(ns + "UnitTest", new XAttribute("id", Id(i)),
                new XElement(ns + "TestMethod", new XAttribute("codeBase", Path.GetFullPath(binary)),
                    new XAttribute("className", r.Method[..r.Method.LastIndexOf('.')]), new XAttribute("name", r.Method[(r.Method.LastIndexOf('.') + 1)..]))))));
        report.Save(Path.Combine(command.Args[command.Args.ToList().IndexOf("--results-directory") + 1], "task.trx"));
    }
}
