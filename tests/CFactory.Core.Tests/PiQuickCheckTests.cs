using CFactory.Core;
using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

public class PiQuickCheckTests
{
    [Theory]
    [InlineData("../elsewhere.csproj", "build", null)]
    [InlineData("C:/elsewhere.csproj", "build", null)]
    [InlineData("A.csproj", "run", null)]
    [InlineData("A.csproj", "test", "")]
    [InlineData("A.csproj", "build", "anything")]
    public void Rejects_invalid_definitions(string project, string operation, string? filter) =>
        Assert.False(PiQuickChecks.Valid("check", new(project, operation, filter)));

    [Fact]
    public async Task Refused_start_restores_only_slot_but_nonzero_exit_spends_it()
    {
        var commands = new FakeCommandRunner().On(
            "dotnet test ./tests/Unit.csproj --nologo --disable-build-servers --filter FullyQualifiedName~Case",
            new FakeCommand(Throws: new CommandStartException("No direct executable on PATH.")),
            FakeCommand.Fail(1));
        var workspace = new Workspace("repo", "work", "branch", "git", "gitfile");
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", "FullyQualifiedName~Case") }, new FakeWorkspaceProvider(), commands, maxCalls: 1);
        var run = checks.Bind(workspace);

        Assert.Equal("unit: could not start dotnet.", await run("unit", null, default));
        Assert.Single(commands.Requests);
        Assert.StartsWith("unit: failed (exit 1)", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        Assert.StartsWith("Denied: no more quick checks", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
    }

    [Fact]
    public async Task Check_runs_only_fixed_arguments_and_budget_resets_per_attempt()
    {
        var commands = new FakeCommandRunner();
        var workspace = new Workspace("repo", "work", "branch", "git", "gitfile");
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("tests/Unit.csproj", "test", "FullyQualifiedName~Case") }, new FakeWorkspaceProvider(), commands, maxCalls: 2);
        var run = checks.Bind(workspace);
        Assert.Equal("Denied: unknown quick check.", await run("unit --extra", null, default));
        Assert.Empty(commands.Requests);
        Assert.Contains("passed", await run("unit", null, default));
        Assert.Single(commands.Requests);
        Assert.Contains("passed", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        Assert.Equal("Denied: no more quick checks are available this attempt. Continue any needed implementation and test edits with the available file tools. Configured authoritative factory verification and review still follow under the normal attempt rules.", await run("unit", null, default));
        Assert.Equal(2, commands.Requests.Count);
        var fresh = checks.Bind(workspace);
        Assert.Contains("passed", await fresh("unit", null, default));
        Assert.Contains("passed", await fresh("unit", null, default));
        Assert.Equal(4, commands.Requests.Count);
        Assert.StartsWith("Denied: no more quick checks", await fresh("unit", null, default));
        Assert.Equal(4, commands.Requests.Count);
        Assert.All(commands.Requests, r => {
            Assert.Equal("dotnet", r.FileName);
            Assert.Equal("work", r.WorkingDirectory);
            Assert.True(r.RequireDirectExecutable);
            Assert.Equal(TimeSpan.FromSeconds(90), r.Timeout);
            Assert.Equal(["test", "./tests/Unit.csproj", "--nologo", "--disable-build-servers", "--filter", "FullyQualifiedName~Case"], r.Args);
        });
    }

    [Fact]
    public async Task Workspace_verification_precedes_launch_and_rejection_prevents_it()
    {
        var workspaces = new FakeWorkspaceProvider();
        workspaces.Delays["verify"] = Timeout.InfiniteTimeSpan;
        var commands = new FakeCommandRunner();
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("Unit.csproj") }, workspaces, commands);
        using var cts = new CancellationTokenSource();
        var run = checks.Bind(new Workspace("repo", "work", "branch", "git", "gitfile"));
        var pending = run("unit", null, cts.Token);
        await workspaces.WaitForCallAsync("verify");
        Assert.Empty(commands.Requests);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Empty(commands.Requests);

        workspaces.Delays.Remove("verify");
        workspaces.Throws["verify"] = new InvalidOperationException("rejected workspace");
        await Assert.ThrowsAsync<InvalidOperationException>(() => run("unit", null, default));
        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task Cancellation_during_command_propagates()
    {
        var workspaces = new FakeWorkspaceProvider();
        var commands = new FakeCommandRunner().On("dotnet build ./Unit.csproj --nologo --disable-build-servers", FakeCommand.Hold());
        var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["unit"] = new("Unit.csproj") }, workspaces, commands);
        using var cts = new CancellationTokenSource();
        var pending = checks.Bind(new Workspace("repo", "work", "branch", "git", "gitfile"))("unit", null, cts.Token);
        await commands.WaitForCallAsync(0);
        Assert.Equal(["verify"], workspaces.Calls);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(commands.SawCancellation);
    }
}

public sealed class PiChangedTestsQuickCheckTests : IDisposable
{
    const string Attributes = "namespace Xunit { public class FactAttribute : System.Attribute {} }\n";

    // Line 4 holds Foo.
    const string ProdSource = """
        namespace N;
        public class P
        {
            public int Foo() => 1;
            public int Bar() => 2;
        }
        """;

    const string UnitTests = """
        namespace N.Tests
        {
            public class UnitTests
            {
                [Xunit.Fact] public void CallsFoo() => new N.P().Foo();
                [Xunit.Fact] public void CallsBar() => new N.P().Bar();
            }
        }
        """;

    const string OtherTests = """
        namespace N.Tests
        {
            public class OtherTests
            {
                [Xunit.Fact] public void AlsoCallsFoo() => new N.P().Foo();
            }
        }
        """;

    const string FooChanged = "diff --git a/src/Prod/P.cs b/src/Prod/P.cs\n--- a/src/Prod/P.cs\n+++ b/src/Prod/P.cs\n@@ -4,1 +4,1 @@\n-    public int Foo() => 0;\n+    public int Foo() => 1;\n";
    const string OnlyData = "diff --git a/src/Prod/data.json b/src/Prod/data.json\n--- a/src/Prod/data.json\n+++ b/src/Prod/data.json\n@@ -1,1 +1,1 @@\n-old\n+new\n";
    const string Build = "dotnet build ./tests/Unit.Tests/Unit.Tests.csproj --nologo --disable-build-servers";

    readonly string root = Directory.CreateTempSubdirectory("cf-pqc-").FullName;
    readonly FakeWorkspaceProvider workspaces = new();
    readonly FakeCommandRunner commands = new();
    readonly TestImpactConfig config = new() { Replaces = ["all"], TestAssemblies = ["tests/*/bin/*.Tests.dll"] };

    public PiChangedTestsQuickCheckTests()
    {
        Write("src/Prod/Prod.csproj", "<Project />");
        Write("src/Prod/P.cs", ProdSource);
        Write("tests/Unit.Tests/Unit.Tests.csproj", "<Project />");
        Write("tests/Other.Tests/Other.Tests.csproj", "<Project />");
        var prod = FixtureCompiler.Compile("Prod", ProdSource, isTest: false);
        var unit = FixtureCompiler.Compile("Unit.Tests", Attributes + UnitTests, isTest: true, prod);
        var other = FixtureCompiler.Compile("Other.Tests", Attributes + OtherTests, isTest: true, prod);
        Save("tests/Unit.Tests/bin/Unit.Tests.dll", unit);
        Save("tests/Unit.Tests/bin/Prod.dll", prod);
        Save("tests/Other.Tests/bin/Other.Tests.dll", other);
        Save("tests/Other.Tests/bin/Prod.dll", prod);
        foreach (var image in new[] { prod, unit, other }) image.Image.Dispose();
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

    TrackedQuickCheck Bind(TestImpactConfig? testImpact) =>
        new PiQuickChecks(new Dictionary<string, PiQuickCheck> { ["changed"] = new("tests/Unit.Tests/Unit.Tests.csproj", "changed-tests") },
            workspaces, commands, testImpact: testImpact).BindTracked(new Workspace("repo", root, "branch", "git", "gitfile"));

    static string Arg(CommandRequest request, string name) => request.Args[request.Args.ToList().IndexOf(name) + 1];

    [Fact]
    public async Task Changed_tests_builds_then_runs_direct_selection_of_that_project()
    {
        workspaces.Diff = FooChanged;
        string? filter = null;
        commands.OnRun = request =>
        {
            if (request.Args[0] != "test") return;
            filter = System.Xml.Linq.XDocument.Load(Arg(request, "--settings")).Root!.Element("RunConfiguration")!.Element("TestCaseFilter")!.Value;
            File.WriteAllText(Path.Combine(Arg(request, "--results-directory"), "quick.trx"),
                SelectedTestExecutionTests.Trx([("N.Tests.UnitTests.CallsFoo", "Passed")]));
        };

        var result = await Bind(config)("changed", null, null, default);

        Assert.StartsWith("changed: passed (ran 1, skipped 0)", result);
        Assert.Equal(2, commands.Requests.Count);
        Assert.Equal(Build, FakeCommandRunner.CommandLine(commands.Requests[0]));
        var run = commands.Requests[1];
        Assert.Equal(["test", Path.Combine(root, "tests", "Unit.Tests", "bin", "Unit.Tests.dll"), "--nologo", "--settings"], run.Args.Take(4));
        Assert.Equal(TimeSpan.FromSeconds(90), run.Timeout);
        Assert.Equal(root, run.WorkingDirectory);
        Assert.Equal("FullyQualifiedName=N.Tests.UnitTests.CallsFoo", filter);
    }

    void TestRunWrites(params (string Method, string Outcome)[] rows) => commands.OnRun = request =>
    {
        if (request.Args[0] == "test" && rows.Length > 0)
            File.WriteAllText(Path.Combine(Arg(request, "--results-directory"), "quick.trx"), SelectedTestExecutionTests.Trx(rows));
    };

    [Fact]
    public async Task Changed_tests_counts_skipped_rows()
    {
        workspaces.Diff = FooChanged;
        commands.OnRun = request =>
        {
            if (request.Args[0] != "test") return;
            var xml = System.Xml.Linq.XDocument.Parse(SelectedTestExecutionTests.Trx(
                [("N.Tests.UnitTests.CallsFoo", "Passed"), ("N.Tests.UnitTests.CallsFoo", "NotExecuted")]));
            System.Xml.Linq.XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var results = xml.Root!.Element(ns + "Results")!.Elements().ToArray();
            var definitions = xml.Root.Element(ns + "TestDefinitions")!.Elements().ToArray();
            for (var i = 0; i < results.Length; i++)
            {
                results[i].SetAttributeValue("executionId", $"10000000-0000-0000-0000-{i + 1:x12}");
                definitions[i].Add(new System.Xml.Linq.XElement(ns + "Execution", new System.Xml.Linq.XAttribute("id", $"10000000-0000-0000-0000-{i + 1:x12}")));
            }
            xml.Save(Path.Combine(Arg(request, "--results-directory"), "quick.trx"));
        };

        var result = await Bind(config)("changed", null, null, default);

        Assert.StartsWith("changed: passed (ran 1, skipped 1)", result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Changed_tests_with_no_selected_test_executed_is_not_run(bool skippedRow)
    {
        workspaces.Diff = FooChanged;
        TestRunWrites(skippedRow ? [("N.Tests.UnitTests.CallsFoo", "NotExecuted")] : []);

        var result = await Bind(config)("changed", null, null, default);

        Assert.Equal("changed: not run: no selected test executed", result);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task Changed_tests_with_a_failed_row_reports_the_failing_test(int exitCode)
    {
        workspaces.Diff = FooChanged;
        TestRunWrites(("N.Tests.UnitTests.CallsFoo", "Failed"));
        commands.Choose = request => request.Args[0] == "test" && exitCode != 0 ? FakeCommand.Fail(exitCode, "Failed N.Tests.UnitTests.CallsFoo") : FakeCommand.Pass();

        var result = await Bind(config)("changed", null, null, default);

        Assert.StartsWith("changed: failed", result);
        Assert.Contains("failed tests: N.Tests.UnitTests.CallsFoo", result);
    }

    [Fact]
    public async Task Changed_tests_reports_build_failure_without_running_tests()
    {
        workspaces.Diff = FooChanged;
        commands.On(Build, FakeCommand.Fail(1, "src/Prod/P.cs(4,5): error CS1002: ; expected"));

        var result = await Bind(config)("changed", null, null, default);

        Assert.StartsWith("changed: failed (exit 1)", result);
        Assert.Contains("CS1002", result);
        Assert.Single(commands.Requests);
    }

    [Fact]
    public async Task Changed_tests_without_related_tests_is_not_run()
    {
        workspaces.Diff = OnlyData;

        var result = await Bind(config)("changed", null, null, default);

        Assert.Equal("changed: not run: no tests reach your changes yet.", result);
        Assert.Single(commands.Requests);
        Assert.Equal("build", commands.Requests[0].Args[0]);
    }

    [Fact]
    public async Task Changed_tests_without_test_impact_config_is_not_run()
    {
        workspaces.Diff = FooChanged;

        var result = await Bind(null)("changed", null, null, default);

        Assert.Equal("changed: not run: testImpact is not configured for this repository.", result);
        Assert.Empty(commands.Requests);
    }
}
