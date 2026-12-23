using System.Text.Json;
using System.Xml.Linq;
using CFactory.Core.TestImpact;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Core.Tests.TestImpact;

public sealed class TestImpactCheckTests : IDisposable
{
    const string Attributes = """
        namespace Xunit { public class FactAttribute : System.Attribute {} }

        """;

    // Lines 4, 5 and 6 hold Foo, Outer and Bar.
    const string ProdSource = """
        namespace N;
        public class P
        {
            public int Foo() => 1;
            public int Outer() => Foo();
            public int Bar() => 2;
        }
        """;

    const string ProdTestsSource = """
        namespace N.Tests
        {
            public class PTests
            {
                [Xunit.Fact] public void CallsFoo() => new N.P().Foo();
                [Xunit.Fact] public void CallsOuter() => new N.P().Outer();
                [Xunit.Fact] public void CallsBar() => new N.P().Bar();
            }
        }
        """;

    const string OtherTestsSource = """
        namespace N.Tests
        {
            public class OTests
            {
                [Xunit.Fact] public void A() => new N.P().Bar();
                [Xunit.Fact] public void B() => new N.P().Bar();
            }
        }
        """;

    static readonly string[] AllTests =
        ["N.Tests.PTests.CallsFoo", "N.Tests.PTests.CallsOuter", "N.Tests.PTests.CallsBar", "N.Tests.OTests.A", "N.Tests.OTests.B"];

    static readonly VerifyCommand Replaced = new() { Name = "solution-tests", Command = "dotnet", Args = ["test", "App.slnx"], TimeoutMinutes = 7 };

    readonly string root = Directory.CreateTempSubdirectory("cf-tic-").FullName;
    readonly FakeWorkspaceProvider workspace = new();
    readonly FakeCommandRunner runner = new();
    readonly FakeAttemptServices output = new();
    readonly FakeTimeProvider clock = new();
    readonly List<string> settings = [];

    public TestImpactCheckTests()
    {
        Write("src/Prod/Prod.csproj", "<Project />");
        Write("src/Prod/P.cs", ProdSource);
        Write("src/Prod/data.json", "{}");
        Write("tests/Prod.Tests/Prod.Tests.csproj", "<Project />");
        Write("tests/Other.Tests/Other.Tests.csproj", "<Project />");
        Write("tests/Other.Tests/OTests.cs", OtherTestsSource);
        var prod = FixtureCompiler.Compile("Prod", ProdSource, isTest: false);
        var prodTests = FixtureCompiler.Compile("Prod.Tests", Attributes + ProdTestsSource, isTest: true, prod);
        var otherTests = FixtureCompiler.Compile("Other.Tests", Attributes + OtherTestsSource, isTest: true, prod);
        Save("tests/Prod.Tests/bin/Prod.Tests.dll", prodTests);
        Save("tests/Prod.Tests/bin/Prod.dll", prod);
        Save("tests/Other.Tests/bin/Other.Tests.dll", otherTests);
        Save("tests/Other.Tests/bin/Prod.dll", prod);
        foreach (var image in new[] { prod, prodTests, otherTests }) image.Image.Dispose();

        // By default every test the run settings name passes.
        runner.OnRun = request =>
        {
            var filter = Filter(request);
            settings.Add(filter);
            WriteTrx(request, Named(filter).Select(n => (n, "Passed")));
        };
    }

    public void Dispose() => Directory.Delete(root, true);

    void Write(string relative, string text)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    void Save(string relative, AssemblyImage image)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        image.Image.Position = 0;
        using var file = File.Create(path);
        image.Image.CopyTo(file);
    }

    static string Arg(CommandRequest request, string name) => request.Args[request.Args.ToList().IndexOf(name) + 1];

    static string Filter(CommandRequest request) =>
        XDocument.Load(Arg(request, "--settings")).Root!.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value;

    /// <summary>The known tests a filter expression selects.</summary>
    static IEnumerable<string> Named(string filter) => filter.Split('|').SelectMany(clause =>
        clause.StartsWith("FullyQualifiedName=", StringComparison.Ordinal)
            ? [clause["FullyQualifiedName=".Length..]]
            : AllTests.Where(t => t.StartsWith(clause["FullyQualifiedName~".Length..], StringComparison.Ordinal)));

    static void WriteTrx(CommandRequest request, IEnumerable<(string Method, string Outcome)> rows) =>
        File.WriteAllText(Path.Combine(Arg(request, "--results-directory"), "task.trx"), SelectedTestExecutionTests.Trx(rows));

    static string ChangeLine(int line, string before, string after) => $"""
        diff --git a/src/Prod/P.cs b/src/Prod/P.cs
        --- a/src/Prod/P.cs
        +++ b/src/Prod/P.cs
        @@ -{line},1 +{line},1 @@
        -{before}
        +{after}

        """.Replace("\r\n", "\n");

    static readonly string FooChanged = ChangeLine(4, "    public int Foo() => 0;", "    public int Foo() => 1;");
    static readonly string OuterChanged = ChangeLine(5, "    public int Outer() => 0;", "    public int Outer() => Foo();");
    static readonly string BarChanged = ChangeLine(6, "    public int Bar() => 0;", "    public int Bar() => 2;");

    static string OtherFileChanged(string path) => $"""
        diff --git a/{path} b/{path}
        --- a/{path}
        +++ b/{path}
        @@ -1,1 +1,1 @@
        -old
        +new

        """.Replace("\r\n", "\n");

    RunContext Context(TaskEvidence? evidence = null)
    {
        var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
            DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root, FinalVerificationEnrolled: true), root)
        { Workspace = new(root, root, "branch", root, "gitdir: fake"), TaskNumber = 1 };
        if (evidence is not null)
        {
            var task = new PlanTask(1, 1, "task", "", ["AC1"], [], Evidence: evidence);
            context.Scope = new(task, 1, 1, [task], null);
        }
        return context;
    }

    TestImpactCheck Check(int budget = 120, params string[] patterns) => new(Replaced,
        new TestImpactConfig { Replaces = [Replaced.Name], TestAssemblies = patterns.Length > 0 ? [.. patterns] : ["tests/*/bin/*.Tests.dll"], BudgetSeconds = budget },
        workspace, runner, clock);

    Task<AttemptFeedback?> RunAsync(RunContext context, TestImpactCheck? check = null) =>
        (check ?? Check()).CheckAsync(context, new(1, []), output, default);

    JsonElement Event(string kind) => JsonDocument.Parse(output.Lines.Last(l => l.Kind == kind).Text).RootElement;

    static string[] Strings(JsonElement array) => [.. array.EnumerateArray().Select(e => e.GetString()!)];

    string Dll(string name) => Path.Combine(root, "tests", name, "bin", name + ".dll");

    [Theory]
    [InlineData("Passed", true)]
    [InlineData("NotExecuted", false)]
    public async Task Truncated_xunit_rows_in_impact_prove_method_but_not_exact_case(string sibling, bool passes)
    {
        workspace.Diff = OuterChanged;
        const string method = "N.Tests.PTests.CallsOuter";
        const string project = "tests/Prod.Tests/Prod.Tests.csproj";
        var context = Context(new TaskEvidence("AC1", "when", "then") { RequiredTests = [method] });
        runner.OnRun = request =>
        {
            var xml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt"));
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            xml.Root!.Element(ns + "Results")!.Elements().Last().SetAttributeValue("outcome", sibling);
            foreach (var definition in xml.Root.Element(ns + "TestDefinitions")!.Elements())
            {
                var testMethod = definition.Element(ns + "TestMethod")!;
                testMethod.SetAttributeValue("className", "N.Tests.PTests");
                testMethod.SetAttributeValue("name", "CallsOuter");
                testMethod.SetAttributeValue("codeBase", Dll("Prod.Tests"));
            }
            xml.Save(Path.Combine(Arg(request, "--results-directory"), "task.trx"));
        };
        Assert.Null(await RunAsync(context));
        var rows = Assert.Single(context.TaskTestEvidence).Results;
        Assert.Equal(2, rows.Count);
        var required = new TaskEvidence("AC1", "when", "then") { RequiredTests = [method] };
        Assert.Equal(passes, TaskExecutionProof.Missing(required, rows, root) is null);
        required = required with { RequiredTests = null, RequiredCases = [new(project, method, rows[0].TestName)] };
        Assert.NotNull(TaskExecutionProof.Missing(required, rows, root));
    }

    [Fact]
    public async Task Mixed_reported_and_missing_producer_cannot_prove_exact_case()
    {
        workspace.Diff = OuterChanged;
        const string method = "N.Tests.PTests.CallsOuter";
        const string project = "tests/Prod.Tests/Prod.Tests.csproj";
        var context = Context(new TaskEvidence("AC1", "when", "then") { RequiredTests = [method] });
        runner.OnRun = request =>
        {
            var xml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt"));
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var definitions = xml.Root!.Element(ns + "TestDefinitions")!.Elements().ToArray();
            foreach (var definition in definitions)
            {
                var testMethod = definition.Element(ns + "TestMethod")!;
                testMethod.SetAttributeValue("className", "N.Tests.PTests");
                testMethod.SetAttributeValue("name", "CallsOuter");
            }
            definitions[0].Element(ns + "TestMethod")!.SetAttributeValue("codeBase", Dll("Prod.Tests"));
            xml.Save(Path.Combine(Arg(request, "--results-directory"), "task.trx"));
        };
        Assert.Null(await RunAsync(context));
        var rows = Assert.Single(context.TaskTestEvidence).Results;
        Assert.Equal(2, rows.Count);
        Assert.Null(TaskExecutionProof.Missing(new TaskEvidence("AC1", "when", "then") { RequiredTests = [method] }, rows, root));
        Assert.NotNull(TaskExecutionProof.Missing(new TaskEvidence("AC1", "when", "then")
            { RequiredCases = [new(project, method, rows[0].TestName)] }, rows, root));
    }

    [Fact]
    public async Task Duplicate_display_across_reports_is_untrusted()
    {
        workspace.Diff = OuterChanged;
        var context = Context(new TaskEvidence("AC1", "when", "then") { RequiredTests = ["N.Tests.PTests.CallsOuter"] });
        runner.OnRun = request =>
        {
            WriteTrx(request, [("N.Tests.PTests.CallsOuter", "Passed")]);
            var directory = Arg(request, "--results-directory");
            File.Copy(Path.Combine(directory, "task.trx"), Path.Combine(directory, "other.trx"));
        };
        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(context));
        Assert.True(error.UntrustedTestResults);
        Assert.Equal("ambiguous test identity across reports", error.ReportProblem);
        Assert.Empty(context.TaskTestEvidence);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reused_identifier_across_different_displays_is_untrusted(bool testId)
    {
        workspace.Diff = OuterChanged;
        var context = Context();
        runner.OnRun = request =>
        {
            WriteTrx(request, [("N.Tests.PTests.CallsOuter", "Passed")]);
            var directory = Arg(request, "--results-directory");
            var xml = XDocument.Load(Path.Combine(directory, "task.trx"));
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            xml.Root!.Element(ns + "Results")!.Elements().Single().SetAttributeValue("executionId", Guid.NewGuid());
            xml.Save(Path.Combine(directory, "task.trx"));
            var result = xml.Root!.Element(ns + "Results")!.Elements().Single();
            var definition = xml.Root.Element(ns + "TestDefinitions")!.Elements().Single();
            result.SetAttributeValue("testName", "different display");
            definition.Element(ns + "TestMethod")!.SetAttributeValue("name", "CallsFoo");
            if (testId)
            {
                var id = Guid.NewGuid();
                result.SetAttributeValue("executionId", id);
                definition.Element(ns + "Execution")?.SetAttributeValue("id", id);
            }
            else
            {
                var id = Guid.NewGuid();
                result.SetAttributeValue("testId", id);
                definition.SetAttributeValue("id", id);
            }
            xml.Save(Path.Combine(directory, "other.trx"));
        };
        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(context));
        Assert.True(error.UntrustedTestResults);
        Assert.Equal("ambiguous test identity across reports", error.ReportProblem);
        Assert.Empty(context.TaskTestEvidence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ambiguous_execution_rows_are_rejected_with_or_without_project(bool verified)
    {
        workspace.Diff = OuterChanged;
        var context = Context(verified ? new TaskEvidence("AC1", "when", "then") { RequiredTests = ["N.Tests.PTests.CallsOuter"] } : null);
        runner.OnRun = request =>
        {
            var xml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "TestData", "xunit-truncated-display.trx.txt"));
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var definitions = xml.Root!.Element(ns + "TestDefinitions")!.Elements().ToArray();
            foreach (var definition in definitions)
            {
                var method = definition.Element(ns + "TestMethod")!;
                method.SetAttributeValue("className", "N.Tests.PTests");
                method.SetAttributeValue("name", "CallsOuter");
                method.SetAttributeValue("codeBase", Dll("Prod.Tests"));
            }
            definitions[1].Element(ns + "Execution")!.Remove();
            xml.Save(Path.Combine(Arg(request, "--results-directory"), "task.trx"));
        };
        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(context));
        Assert.True(error.UntrustedTestResults);
        Assert.Equal("ambiguous test execution identity", error.ReportProblem);
        Assert.Empty(context.TaskTestEvidence);
    }

    [Fact]
    public async Task Runs_only_selected_tests_through_run_settings()
    {
        workspace.Diff = OuterChanged;
        var context = Context();

        Assert.Null(await RunAsync(context));

        var request = Assert.Single(runner.Requests);
        Assert.Equal("dotnet", request.FileName);
        Assert.Equal(["test", Dll("Prod.Tests"), "--nologo", "--settings"], request.Args.Take(4));
        Assert.Equal(["--logger", "trx;LogFilePrefix=task"], request.Args.TakeLast(2));
        Assert.DoesNotContain("App.slnx", request.Args);
        Assert.Equal(TimeSpan.FromMinutes(7), request.Timeout);
        Assert.Equal(["FullyQualifiedName=N.Tests.PTests.CallsOuter"], settings);
        var evidence = Assert.Single(context.TaskTestEvidence);
        Assert.Equal(("solution-tests", "selected tests"), (evidence.Command, evidence.Scope));
        Assert.Equal("N.Tests.PTests.CallsOuter", Assert.Single(evidence.Results).Method);
        var selection = Event("test-impact-selection");
        Assert.Equal(["N.Tests.PTests.CallsOuter"], Strings(selection.GetProperty("direct")));
        Assert.Equal(1, selection.GetProperty("changedMembers").GetInt32());
        var durable = Event("test-impact-evidence");
        Assert.Equal(1, durable.GetProperty("resultRows").GetInt32());
        Assert.Equal(1, durable.GetProperty("ran").GetProperty("direct").GetInt32());
        Assert.False(Directory.Exists(Path.GetDirectoryName(Arg(request, "--settings"))));
    }

    [Fact]
    public async Task No_related_tests_passes_without_running_anything()
    {
        workspace.Diff = OtherFileChanged("settings.json");

        Assert.Null(await RunAsync(Context()));

        Assert.Empty(runner.Requests);
        Assert.Contains(("system", "test-impact: no related tests for this change; left to the final run"), output.Lines);
        Assert.Contains(("system", "test-impact: left to the final run: settings.json"), output.Lines);
        Assert.Equal(["settings.json"], Strings(Event("test-impact-selection").GetProperty("leftToFinalRun")));
        Assert.Equal(0, Event("test-impact-evidence").GetProperty("resultRows").GetInt32());
    }

    [Fact]
    public async Task Unmatched_assembly_pattern_is_a_tool_failure_naming_the_pattern()
    {
        workspace.Diff = OuterChanged;

        var error = await Assert.ThrowsAsync<StepFailedException>(() =>
            RunAsync(Context(), Check(120, "tests/*/bin/*.Tests.dll", "missing/*.dll")));

        Assert.Contains("No test assembly matches 'missing/*.dll' after the build.", error.Message);
        Assert.Equal("tool failure", error.FailureKind);
        Assert.Empty(runner.Requests);
    }

    [Fact]
    public async Task Failed_test_row_is_returned_as_feedback()
    {
        workspace.Diff = OuterChanged;
        runner.Choose = _ => FakeCommand.Fail(1, "Failed N.Tests.PTests.CallsOuter");
        runner.OnRun = request => WriteTrx(request, [("N.Tests.PTests.CallsOuter", "Failed")]);
        var context = Context();

        var feedback = await RunAsync(context);

        Assert.Equal("exit-code", feedback!.Reason);
        Assert.Empty(context.TaskTestEvidence);
        Assert.Equal(feedback.Summary, Event("test-impact-evidence").GetProperty("error").GetString());
    }

    [Fact]
    public async Task Missing_trx_is_a_tool_failure_not_feedback()
    {
        workspace.Diff = OuterChanged;
        runner.Choose = _ => FakeCommand.Fail(1, "testhost crashed");
        runner.OnRun = null;

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Equal("tool failure", error.FailureKind);
        Assert.Contains("testhost crashed", error.Message);
    }

    [Fact]
    public async Task Selected_test_absent_from_results_is_a_tool_failure()
    {
        workspace.Diff = OuterChanged;
        runner.OnRun = request => WriteTrx(request, [("N.Tests.PTests.CallsFoo", "Passed")]);

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Equal("tool failure", error.FailureKind);
        Assert.Contains("N.Tests.PTests.CallsOuter", error.Message);
    }

    [Theory]
    [InlineData(@"C:\work tree\tests\TaskTimelineTests.cs(92,36): error xUnit2031: Use the predicate overload. [Host.Tests.csproj]", false, true)]
    [InlineData("src/App.cs(5,2): error CA1822: Mark members as static.", false, true)]
    [InlineData("src/App.cs(5,2): warning CA1822: Mark members as static.", false, false)]
    [InlineData("testhost: error xUnit2031: adapter failed to initialize", false, false)]
    [InlineData("Sdk.targets(3,4): error MSB4018: task failed unexpectedly", false, false)]
    [InlineData("tests/AppTests.cs(92,36): error xUnit2031: Use the predicate overload.", true, false)]
    public async Task Only_actionable_analyzer_errors_get_coding_feedback_without_trx(string line, bool timedOut, bool actionable)
    {
        workspace.Diff = OuterChanged;
        runner.Choose = _ => timedOut ? FakeCommand.Timeout(line) : FakeCommand.Fail(1, line);
        runner.OnRun = null;

        var check = RunAsync(Context());

        if (actionable)
        {
            var feedback = await check;
            Assert.Equal("exit-code", feedback!.Reason);
            Assert.Contains(line.Split(": error ")[1].Split(':')[0], feedback.Details);
        }
        else
        {
            var error = await Assert.ThrowsAsync<StepFailedException>(() => check);
            Assert.Contains("trustworthy results", error.Message);
            Assert.Equal("tool failure", error.FailureKind);
        }
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Timeout_is_a_tool_failure_even_with_passing_rows()
    {
        workspace.Diff = OuterChanged;
        runner.Choose = _ => FakeCommand.Timeout();

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Equal("tool failure", error.FailureKind);
        Assert.Contains("trustworthy results", error.Message);
    }

    [Fact]
    public async Task Exit_zero_without_trx_is_a_tool_failure()
    {
        workspace.Diff = OuterChanged;
        runner.OnRun = null;

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.True(error.UntrustedTestResults);
        Assert.Equal("tool failure", error.FailureKind);
        Assert.Contains("trustworthy results", error.Message);
    }

    [Fact]
    public async Task Exit_zero_with_a_failed_row_is_a_tool_failure()
    {
        workspace.Diff = OuterChanged;
        runner.OnRun = request => WriteTrx(request, [("N.Tests.PTests.CallsOuter", "Failed")]);

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Equal("tool failure", error.FailureKind);
        Assert.Contains("runner reported success", error.Message);
    }

    [Fact]
    public async Task Skipped_selected_test_passes_but_is_reported()
    {
        workspace.Diff = OuterChanged;
        runner.OnRun = request => WriteTrx(request, [("N.Tests.PTests.CallsOuter", "NotExecuted")]);
        var context = Context();

        Assert.Null(await RunAsync(context));

        Assert.Equal(1, Event("test-impact-evidence").GetProperty("skipped").GetInt32());
        Assert.Contains(("system", "test-impact: 1 selected tests did not execute (skipped): N.Tests.PTests.CallsOuter"), output.Lines);
        Assert.Equal(SelectedTestOutcome.Skipped, Assert.Single(Assert.Single(context.TaskTestEvidence).Results).Outcome);
    }

    [Fact]
    public async Task Worktree_mutation_is_detected_through_the_diff_without_snapshots()
    {
        workspace.Diff = OuterChanged;
        var passing = runner.OnRun!;
        runner.OnRun = request => { passing(request); workspace.Diff = FooChanged; };

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Contains("mutated", error.Message);
    }

    [Fact]
    public async Task Duplicate_assembly_name_is_read_once_and_reported()
    {
        workspace.Diff = OuterChanged;
        Directory.CreateDirectory(Path.Combine(root, "tests", "Copy", "bin"));
        File.Copy(Dll("Prod.Tests"), Path.Combine(root, "tests", "Copy", "bin", "Prod.Tests.dll"));

        Assert.Null(await RunAsync(Context()));

        // The copy under the directory of the project that builds Prod.Tests wins over the copy elsewhere.
        Assert.Contains(("system", $"test-impact: skipped duplicate assembly {Path.Combine(root, "tests", "Copy", "bin", "Prod.Tests.dll")} (already read {Dll("Prod.Tests")})"), output.Lines);
        Assert.Equal(Dll("Prod.Tests"), Assert.Single(runner.Requests).Args[1]);
    }

    [Fact]
    public async Task Test_assembly_without_a_project_is_skipped_and_reported()
    {
        workspace.Diff = OuterChanged;
        var orphan = Path.Combine(root, "tests", "Gone.Tests", "bin", "Gone.Tests.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
        File.Copy(Dll("Other.Tests"), orphan);

        Assert.Null(await RunAsync(Context()));

        Assert.Contains(("system", $"test-impact: skipped test assembly with no project {orphan}"), output.Lines);
    }

    [Fact]
    public async Task One_hop_tier_is_trimmed_when_direct_tier_used_the_budget()
    {
        workspace.Diff = FooChanged;
        var passing = runner.OnRun!;
        runner.OnRun = request => { passing(request); clock.Advance(TimeSpan.FromSeconds(121)); };

        Assert.Null(await RunAsync(Context()));

        Assert.Equal(["FullyQualifiedName=N.Tests.PTests.CallsFoo"], settings);
        Assert.Equal(["N.Tests.PTests.CallsOuter"], Strings(Event("test-impact-selection").GetProperty("oneHop")));
        var durable = Event("test-impact-evidence");
        Assert.Equal(1, durable.GetProperty("ran").GetProperty("direct").GetInt32());
        Assert.Equal(0, durable.GetProperty("ran").GetProperty("oneHop").GetInt32());
        Assert.Equal(1, durable.GetProperty("trimmed").GetProperty("oneHop").GetInt32());
    }

    [Fact]
    public async Task Direct_tier_runs_even_when_budget_is_one_second()
    {
        workspace.Diff = BarChanged;
        var passing = runner.OnRun!;
        runner.OnRun = request => { passing(request); clock.Advance(TimeSpan.FromSeconds(5)); };

        Assert.Null(await RunAsync(Context(), Check(budget: 1)));

        Assert.Equal([Dll("Other.Tests"), Dll("Prod.Tests")], runner.Requests.Select(r => r.Args[1]).Order(StringComparer.Ordinal));
        Assert.Equal(3, Event("test-impact-evidence").GetProperty("ran").GetProperty("direct").GetInt32());
    }

    [Fact]
    public async Task Unmappable_assemblies_start_only_while_budget_remains()
    {
        workspace.Diff = OtherFileChanged("src/Prod/data.json");
        var passing = runner.OnRun!;
        runner.OnRun = request => { passing(request); clock.Advance(TimeSpan.FromSeconds(121)); };

        Assert.Null(await RunAsync(Context()));

        // The smaller assembly comes first; the second would start after the budget.
        Assert.Equal(Dll("Other.Tests"), Assert.Single(runner.Requests).Args[1]);
        Assert.Equal(["FullyQualifiedName~N.Tests.OTests."], settings);
        var durable = Event("test-impact-evidence");
        Assert.Equal(2, durable.GetProperty("ran").GetProperty("unmappable").GetInt32());
        Assert.Equal(3, durable.GetProperty("trimmed").GetProperty("unmappable").GetInt32());
        Assert.Equal(1, durable.GetProperty("unmappableListsRun").GetInt32());
    }

    [Fact]
    public async Task Fixture_files_and_required_tests_are_added()
    {
        workspace.Diff = OtherFileChanged("settings.json");
        var evidence = new TaskEvidence("AC1", "when", "then")
        {
            FixtureFiles = ["tests/Other.Tests/OTests.cs"],
            RequiredTests = ["N.Tests.PTests.CallsBar"],
        };

        Assert.Null(await RunAsync(Context(evidence)));

        Assert.Equal(["N.Tests.OTests.A", "N.Tests.OTests.B", "N.Tests.PTests.CallsBar"],
            Strings(Event("test-impact-selection").GetProperty("direct")));
        Assert.Equal(["FullyQualifiedName=N.Tests.PTests.CallsBar", "FullyQualifiedName~N.Tests.OTests."], settings.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(output.Lines, l => l.Text == "test-impact: no related tests for this change; left to the final run");
    }

    [Fact]
    public async Task Required_tests_missing_from_the_map_are_recorded_and_reported()
    {
        workspace.Diff = OuterChanged;
        var evidence = new TaskEvidence("AC1", "when", "then") { RequiredTests = ["N.Tests.PTests.CallsBar", "N.Tests.Gone.Missing"] };

        Assert.Null(await RunAsync(Context(evidence)));

        Assert.Equal(["N.Tests.Gone.Missing"], Strings(Event("test-impact-selection").GetProperty("unmatchedRequiredTests")));
        Assert.Contains(("system", "test-impact: required tests not found in the map: N.Tests.Gone.Missing"), output.Lines);
    }

    [Fact]
    public async Task Changed_members_whose_type_the_map_lacks_are_recorded_and_reported()
    {
        Write("src/Prod/Q.cs", "namespace N;\npublic class Q\n{\n    public int M() => 1;\n}\n");
        workspace.Diff = OuterChanged + """
            diff --git a/src/Prod/Q.cs b/src/Prod/Q.cs
            --- a/src/Prod/Q.cs
            +++ b/src/Prod/Q.cs
            @@ -4,1 +4,1 @@
            -    public int M() => 0;
            +    public int M() => 1;

            """.Replace("\r\n", "\n");

        Assert.Null(await RunAsync(Context()));

        Assert.Equal(["N.Q::M"], Strings(Event("test-impact-selection").GetProperty("unmappedChangedMembers")));
        Assert.Contains(("system", "test-impact: changed members not in the map: N.Q::M"), output.Lines);
        Assert.Empty(Strings(Event("test-impact-selection").GetProperty("unmatchedRequiredTests")));
    }

    [Fact]
    public async Task Check_covering_several_replaced_commands_says_so()
    {
        workspace.Diff = OuterChanged;
        var check = new TestImpactCheck(Replaced,
            new TestImpactConfig { Replaces = [Replaced.Name, "integration", "e2e"], TestAssemblies = ["tests/*/bin/*.Tests.dll"] },
            workspace, runner, clock, alsoReplaces: ["integration", "e2e"]);

        Assert.Null(await RunAsync(Context(), check));

        Assert.Single(output.Lines, l => l == ("system", "test-impact: also replaces integration, e2e; one selection covers all test assemblies"));
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Reopened_worktree_selects_the_same_tests()
    {
        workspace.Diff = FooChanged;

        Assert.Null(await RunAsync(Context()));
        var first = output.Lines.Single(l => l.Kind == "test-impact-selection").Text;
        output.Lines.Clear();
        Assert.Null(await RunAsync(Context(), Check()));
        var second = output.Lines.Single(l => l.Kind == "test-impact-selection").Text;

        Assert.Equal(first, second);
        Assert.Contains("N.Tests.PTests.CallsFoo", first);
    }

    [Fact]
    public async Task Worktree_mutation_during_tests_fails_the_step()
    {
        workspace.Diff = OuterChanged;
        workspace.Snapshots = ["before", "after"];

        var error = await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(Context()));

        Assert.Contains("mutated", error.Message);
        Assert.Single(runner.Requests);
    }

    [Fact]
    public async Task Selection_requires_final_verification_enrollment()
    {
        workspace.Diff = OuterChanged;
        var context = Context();
        context.Run = context.Run with { FinalVerificationEnrolled = false };

        await Assert.ThrowsAsync<StepFailedException>(() => RunAsync(context));

        Assert.Empty(runner.Requests);
    }

    [Fact]
    public void Runner_time_unions_overlapping_spans_and_does_not_guess_missing_times()
    {
        var start = DateTimeOffset.UtcNow;
        var a = new SelectedTestProjectEvidence("p", [], [], null) { StartedAt = start, FinishedAt = start.AddSeconds(3) };
        var b = a with { StartedAt = start.AddSeconds(1), FinishedAt = start.AddSeconds(4) };
        Assert.Equal(4000L, TestImpactCheck.RunnerMilliseconds([a, b], TimeSpan.FromSeconds(6)));
        Assert.Null(TestImpactCheck.RunnerMilliseconds([a, b with { FinishedAt = null }], TimeSpan.FromSeconds(6)));
    }
}
