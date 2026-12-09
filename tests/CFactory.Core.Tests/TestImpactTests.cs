using CFactory.Core;

namespace CFactory.Core.Tests;

// xUnit v2 reports a thrown dynamic skip as a failure. Set Skip during discovery instead.
public sealed class FileSymbolicLinkFactAttribute : FactAttribute
{
    private const int PrivilegeNotHeld = unchecked((int)0x80070522); // HRESULT_FROM_WIN32(ERROR_PRIVILEGE_NOT_HELD)

    public FileSymbolicLinkFactAttribute()
    {
        var probe = Directory.CreateTempSubdirectory();
        try
        {
            var target = Path.Combine(probe.FullName, "target");
            File.WriteAllText(target, "probe");
            try
            {
                File.CreateSymbolicLink(Path.Combine(probe.FullName, "link"), target);
            }
            catch (Exception ex) when (ex is PlatformNotSupportedException ||
                (OperatingSystem.IsWindows() && ex.HResult == PrivilegeNotHeld))
            {
                Skip = $"File symbolic links unavailable: {ex.Message}";
            }
        }
        finally { probe.Delete(true); }
    }
}

public sealed partial class TestImpactTests
{
    private static readonly VerifyCommand Command = new() { Name = "tests", Command = "dotnet", Args = ["test", "tests/App.Tests/App.Tests.csproj"] };
    private static readonly string Root = CreateRoot();
    private static string CreateRoot()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        var dir = Directory.CreateDirectory(Path.Combine(root, "tests", "App.Tests"));
        File.WriteAllText(Path.Combine(dir.FullName, "ConsumerTests.cs"), "namespace App.Tests; class ConsumerTests { }");
        File.WriteAllText(Path.Combine(dir.FullName, "ConsumerTests.More.cs"), "namespace App.Tests; partial class ConsumerTests { }");
        var src = Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(src.FullName, "App.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(src.FullName, "Product.cs"), "class Product { }");
        return root;
    }
    private static RunContext Context() => new(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
        DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: Root, FinalVerificationEnrolled: true), Root)
        { Workspace = new(Root, Root, "branch", Root, "gitdir: fake"), TaskNumber = 1 };

    private sealed class Commands(Func<int, (int Exit, string? Trx)> answer, string diagnostic = "runner diagnostic", bool timedOut = false) : ICommandRunner
    {
        public List<CommandRequest> Calls { get; } = [];
        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            var (code, trx) = answer(Calls.Count);
            Calls.Add(request);
            var args = request.Args.ToList();
            if (trx is not null) File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"), trx);
            await onLine(code == 0 ? "OK" : diagnostic);
            return new(code, timedOut, TimeSpan.FromSeconds(1));
        }
    }

    [Theory]
    [InlineData("tests/App.Tests/ChangedTests.cs", true, true)]
    [InlineData("settings.json", true, false)]
    [InlineData("tests/App.Tests/ChangedTests.cs", false, false)]
    public async Task Requested_unchanged_fixture_adds_evidence_without_narrowing_existing_scope(string changed, bool safeFixture, bool filtered)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            foreach (var name in new[] { "ChangedTests", "ReplacementTests" })
                File.WriteAllText(Path.Combine(dir.FullName, name + ".cs"), $"namespace App.Tests; class {name} {{ }}");
            if (!safeFixture) File.AppendAllText(Path.Combine(dir.FullName, "ReplacementTests.cs"), " class Helper {} ");
            using var json = System.Text.Json.JsonDocument.Parse("""
                [{"title":"prune","criteria":["AC1"],"evidence":{"criterion":"AC1","condition":"pruned","expected":"covered",
                  "fixtureFiles":["tests/App.Tests/ReplacementTests.cs"]}}]
                """);
            var draft = Assert.Single(TaskPlan.Read(json.RootElement, ["AC1"], new HashSet<string> { "AC1" }, 2)!);
            var task = new PlanTask(1, 1, draft.Title, "", draft.Criteria, [], Evidence: draft.Evidence);
            var context = new RunContext(Context().Run, root.FullName) { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"),
                Scope = new(task, 1, 1, [task], null), TaskNumber = 1 };
            var commands = new Commands(_ => (0, SelectedTestExecutionTests.Trx([("App.Tests.ChangedTests.Bytes", "Passed"), ("App.Tests.ReplacementTests.Head", "Passed")])));
            var ws = new FakeWorkspaceProvider { ChangedFiles = [[changed]] };
            Assert.Null(await FixtureCheck(Command, ws, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            var args = Assert.Single(commands.Calls).Args;
            Assert.Equal(filtered, args.Contains("--filter"));
            if (filtered) Assert.Contains("FullyQualifiedName~.ChangedTests.|FullyQualifiedName~.ReplacementTests.", args);
            var evidence = Assert.Single(context.TaskTestEvidence).ForReview([changed]);
            Assert.Contains(evidence.Results, r => r.Method == "App.Tests.ReplacementTests.Head" && r.Outcome == SelectedTestOutcome.Passed);
        }
        finally { root.Delete(true); }
    }

    private const string Method = "App.Tests.ConsumerTests.Dependency";
    private static string Trx(string method = Method, string outcome = "Passed") => SelectedTestExecutionTests.Trx([(method, outcome)]);
    // Ownership is an explicit test-fixture contract, not a production directory heuristic.
    private sealed class Inputs : ITestInputResolver
    {
        internal static TestInputOwnership Ownership(string root)
        {
            var production = new HashSet<string>(StringComparer.Ordinal)
                { "src/Product.cs", "lib/Product.cs", "src/LoadTests.cs", "tests/Support/TestClock.cs" };
            var tests = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(root, p).Replace('\\', '/')).Where(p => !production.Contains(p)).ToHashSet(StringComparer.Ordinal);
            return new(tests, production);
        }
        public Task<TestInputOwnership> ResolveAsync(string root, VerifyCommand command, CancellationToken ct) => Task.FromResult(Ownership(root));
    }

    private static TestImpactCheck FixtureCheck(VerifyCommand command, IWorkspaceProvider workspace, ICommandRunner commands) =>
        new(command, workspace, commands, new Inputs());

    private static TestImpactCheck Check(Commands commands) => FixtureCheck(Command,
        new FakeWorkspaceProvider { ChangedFiles = [["tests/App.Tests/ConsumerTests.cs", "src/Product.cs"]] }, commands);

    [Theory]
    [InlineData("ConsumerTests.cs", "public class ConsumerTests { }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.More.cs", "public partial class ConsumerTests { }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests {} class OtherTests {}", FixtureIdentificationKind.Different, "ConsumerTests,OtherTests")]
    [InlineData("ConsumerTests.cs", "// class ConsumerTests\nclass OtherTests {}", FixtureIdentificationKind.Different, "OtherTests")]
    [InlineData("ConsumerTests.cs", "/* class ConsumerTests {} */ class OtherTests {}", FixtureIdentificationKind.Different, "OtherTests")]
    [InlineData("ConsumerTests.cs", "class OtherTests { string x = \"class ConsumerTests\"; }", FixtureIdentificationKind.Different, "OtherTests")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests {}\n// note\rclass OtherTests {}\n", FixtureIdentificationKind.Different, "ConsumerTests,OtherTests")]
    [InlineData("ConsumerTests.cs", "[Trait(\"category\", \"class OtherTests\")] class ConsumerTests { void Test() { var x = \"a\\\".txt\"; var c = 'x'; } }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests :", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests { void Test() { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : Base.Tests, Other { }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : Base, new { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : Base, __arglist { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : __makeref { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : __reftype { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : __refvalue { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "public class ConsumerTests : object { [Xunit.Fact] public void Smoke() { } }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : Base.object { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : object.Base { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class object { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests : Base.class { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class new { }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests { string s = $\"class OtherTests\"; }", FixtureIdentificationKind.Matching, "ConsumerTests")]
    [InlineData("ConsumerTests.cs", "#if TEST\nclass ConsumerTests {}\n#endif", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "file class ConsumerTests {}", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "class ConsumerTests {} file class OtherTests {}", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "record ConsumerTests;", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "/* incomplete", FixtureIdentificationKind.Unknown, "")]
    public void Fixture_identification_is_conservative(string filename, string source, object kind, string names)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, filename), source);
            var result = FixtureFileIdentification.Identify(root.FullName, filename);
            Assert.Equal(kind, result.Kind);
            Assert.Equal(names.Length == 0 ? [] : names.Split(','), result.Names);
            Assert.Equal(FixtureIdentificationKind.Unknown, FixtureFileIdentification.Identify(root.FullName, "missing.cs").Kind);
            Assert.Equal(FixtureIdentificationKind.Unknown, FixtureFileIdentification.Identify(root.FullName, "../outside.cs").Kind);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("partial public class ConsumerTests {}", false)]
    [InlineData("public partial class ConsumerTests {}", true)]
    public void Partial_hint_depends_on_modifier_order(string source, bool expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "ConsumerTests.cs"), source);
            Assert.Equal(expected, FixtureFileIdentification.Identify(root.FullName, "ConsumerTests.cs").IsPartial);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("class Product { private int[] values = new int[1]; }", false)]
    [InlineData("class Product { [Fact] public void Test() { int[] values = new int[1]; } }", true)]
    [InlineData("[Fixture] class Product { private int[] values = new int[1]; }", true)]
    [InlineData("class Product { private string[] values = new string[16]; [Fact] public void Test() { } }", true)]
    [InlineData("class Product : Base { }", true)]
    [InlineData("class Product { private System.String[] values = new System.String[1]; }", true)]
    [InlineData("class Product { void M() { var values = new Café[1]; } }", true)]
    [InlineData("class Product { System.Collections.Generic.List<int>[] items; }", true)]
    [InlineData("class Product { int[][] items; }", false)]
    public void Array_syntax_does_not_hide_possible_fixture_declarations(string source, bool hasAttributes)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "Product.cs"), source);
            Assert.Equal(hasAttributes, FixtureFileIdentification.Identify(root.FullName, "Product.cs").HasAttributes);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("ProductTests", "int", "1")]
    [InlineData("ProductTests", "int", "16")]
    [InlineData("ProductTests", "string", "1")]
    [InlineData("ConsumerTests", "int", "1")]
    [InlineData("ConsumerTests", "int", "16")]
    [InlineData("ConsumerTests", "string", "1")]
    public async Task Array_bearing_source_preserves_selected_dispatch_and_evidence(string fixture, string elementType, string size)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var src = root.CreateSubdirectory("src");
            var tests = root.CreateSubdirectory("tests/App.Tests");
            File.WriteAllText(Path.Combine(src.FullName, "Product.cs"), $"class Product {{ private {elementType}[] values = new {elementType}[{size}]; }}");
            File.WriteAllText(Path.Combine(tests.FullName, fixture + ".cs"), $"class {fixture} {{ Product product; }}");
            var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root.FullName, FinalVerificationEnrolled: true), root.FullName)
                { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var method = $"App.Tests.{fixture}.Works";
            var commands = new Commands(_ => (0, Trx(method)));
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["src/Product.cs"]] };
            Assert.Null(await FixtureCheck(Command, workspace, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            var args = Assert.Single(commands.Calls).Args;
            Assert.Equal(Command.Args.Concat(new[] { "--filter", $"FullyQualifiedName~.{fixture}.", "--results-directory" }), args.Take(Command.Args.Count + 3));
            Assert.Equal(new[] { "--logger", "trx;LogFilePrefix=task" }, args.TakeLast(2));
            var evidence = Assert.Single(context.TaskTestEvidence);
            Assert.Equal("selected classes", evidence.Scope);
            Assert.Equal(new[] { fixture }, evidence.Classes);
            Assert.Equal(new SelectedTestActual(method, method, SelectedTestOutcome.Passed), Assert.Single(evidence.Results));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("\"\"\"\n#if X\nclass OtherTests {}\n#endif\n\"\"\"", false)]
    [InlineData("\"\"\"\n#if X\nclass OtherTests {}\n#endif\n\"\"\"", true)]
    [InlineData("$\"class OtherTests {{ }}\"", false)]
    [InlineData("$\"class OtherTests {{ }}\"", true)]
    [InlineData("@\"class OtherTests {}\"", false)]
    [InlineData("@\"class OtherTests {}\"", true)]
    public async Task String_literals_dispatch_selected_class(string literal, bool field)
    {
        var member = field ? $"string value = {literal};" : $"void Test() {{ var value = {literal}; }}";
        await AssertDispatch($"namespace App.Tests; class ConsumerTests {{ {member} }}", true);
    }

    [Fact]
    public async Task Unicode_local_identifier_preserves_selected_dispatch() =>
        await AssertDispatch("namespace App.Tests; public class ConsumerTests { void Smoke() { int café = 1; System.Console.WriteLine(café); } }", true);

    [Theory]
    [InlineData("namespace App.Tests; class ConsumerTests<T> {}")]
    [InlineData("namespace App.Tests; struct ConsumerTests {}")]
    [InlineData("namespace App.Tests; interface ConsumerTests {}")]
    [InlineData("namespace App.Tests; class ConsumerTests { class Nested {} }")]
    [InlineData("namespace App.Tests; class ConsumerTests { void Test() { int x = ; } }")]
    [InlineData("namespace App.Tests; class ConsumerTests {}\n#if NEVER\nclass Other {}\n#endif")]
    [InlineData("namespace App.Tests; class ConsumerTests(int x) {}")]
    [InlineData("namespace App.Tests; class ConsumerTests : Base<int> {}")]
    [InlineData("namespace App.Tests; class @ConsumerTests {}")]
    [InlineData("namespace App.Tests; public partial class ConsumerTests;")]
    public async Task Unsafe_fixture_syntax_dispatches_original_scope_first(string source) => await AssertDispatch(source, false);

    [Theory]
    [InlineData("OuterTests", true)]
    [InlineData("OuterChecks", false)]
    public async Task Private_sealed_primary_constructor_helper_preserves_the_filename_gate(string fixture, bool selected) =>
        await AssertDispatch($$"""
            namespace App.Tests;
            public class {{fixture}}
            {
                [Xunit.Fact] public void Dependency() => Xunit.Assert.Equal(42, new Helper(42).Value);
                private sealed class Helper(int value) { public int Value => value; }
            }
            """, selected, fixture);

    private static async Task AssertDispatch(string source, bool selected, string fixture = "ConsumerTests")
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            File.WriteAllText(Path.Combine(dir.FullName, fixture + ".cs"), source);
            var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root.FullName, FinalVerificationEnrolled: true), root.FullName)
                { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var commands = new Commands(_ => (0, Trx($"App.Tests.{fixture}.Dependency")));
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [[$"tests/App.Tests/{fixture}.cs"]] };
            Assert.Null(await FixtureCheck(Command, workspace, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            var args = Assert.Single(commands.Calls).Args;
            if (selected)
            {
                Assert.Equal(Command.Args.Concat(new[] { "--filter", $"FullyQualifiedName~.{fixture}." }), args.Take(Command.Args.Count + 2));
                var evidence = Assert.Single(context.TaskTestEvidence);
                Assert.Equal("selected classes", evidence.Scope);
                Assert.Equal(new[] { fixture }, evidence.Classes);
            }
            else Assert.DoesNotContain("--filter", args);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(1000000, FixtureIdentificationKind.Matching)]
    [InlineData(1000001, FixtureIdentificationKind.Unknown)]
    public void Fixture_size_limit_is_inclusive(int size, object expected)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string prefix = "class ConsumerTests {} //";
            File.WriteAllText(Path.Combine(root.FullName, "ConsumerTests.cs"), prefix + new string('a', size - prefix.Length));
            Assert.Equal(expected, FixtureFileIdentification.Identify(root.FullName, "ConsumerTests.cs").Kind);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Fixture_byte_limit_is_guarded()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string prefix = "class ConsumerTests {} //";
            File.WriteAllText(Path.Combine(root.FullName, "ConsumerTests.cs"), prefix + new string('é', (1000000 - prefix.Length) / 2 + 1));
            Assert.Equal(FixtureIdentificationKind.Unknown, FixtureFileIdentification.Identify(root.FullName, "ConsumerTests.cs").Kind);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Exclusive_file_is_unreadable_to_identifier()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(root.FullName, "ConsumerTests.cs");
            File.WriteAllText(path, "class ConsumerTests {}");
            using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            Assert.Equal(FixtureIdentificationKind.Unknown, FixtureFileIdentification.Identify(root.FullName, "ConsumerTests.cs").Kind);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Fixture_file_reparse_attribute_is_guarded_without_symlink_privileges()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            const string path = "ConsumerTests.cs";
            var fixture = Path.Combine(root.FullName, path);
            File.WriteAllText(fixture, "class ConsumerTests {}");
            Assert.Equal(FixtureIdentificationKind.Matching, FixtureFileIdentification.Identify(root.FullName, path).Kind);
            var result = FixtureFileIdentification.Identify(root.FullName, path, candidate =>
                File.GetAttributes(candidate) | (candidate == fixture ? FileAttributes.ReparsePoint : 0));
            Assert.Equal(FixtureIdentificationKind.Unknown, result.Kind);
        }
        finally { root.Delete(true); }
    }

    [FileSymbolicLinkFact]
    public void Fixture_file_link_is_guarded() => AssertFixtureLinkIsGuarded(ancestor: false);

    [JunctionFact]
    public void Fixture_ancestor_link_is_guarded() => AssertFixtureLinkIsGuarded(ancestor: true);

    private static void AssertFixtureLinkIsGuarded(bool ancestor)
    {
        var sandbox = Directory.CreateTempSubdirectory();
        var root = Path.Combine(sandbox.FullName, "workspace");
        var outside = Path.Combine(sandbox.FullName, "outside");
        var link = Path.Combine(root, ancestor ? "linkdir" : "ConsumerTests.cs");
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outside);
            const string source = "class ConsumerTests {}";
            var target = Path.Combine(outside, "ConsumerTests.cs");
            File.WriteAllText(target, source);
            if (ancestor) Assert.True(Junctions.TryCreate(link, outside), "could not create the ancestor link");
            else File.CreateSymbolicLink(link, target);

            var path = ancestor ? "linkdir/ConsumerTests.cs" : "ConsumerTests.cs";
            Assert.Equal(source, File.ReadAllText(Path.Combine(root, path)));
            Assert.Equal(FixtureIdentificationKind.Unknown, FixtureFileIdentification.Identify(root, path).Kind);
        }
        finally
        {
            // Delete a directory link explicitly before recursively removing the sandbox.
            if (ancestor && Directory.Exists(link)) Directory.Delete(link);
            sandbox.Delete(true);
        }
    }

    [Fact]
    public async Task Uses_configured_command_once_without_an_agent_or_discovery_process()
    {
        var commands = new Commands(_ => (0, Trx()));
        var context = Context();
        var output = new FakeAttemptServices();
        Assert.Null(await Check(commands).CheckAsync(context, new(1, []), output, default));
        Assert.Contains("FullyQualifiedName~.ConsumerTests.", Assert.Single(commands.Calls).Args);
        var evidence = Assert.Single(context.TaskTestEvidence);
        Assert.Equal("selected classes", evidence.Scope);
        Assert.Equal(new SelectedTestActual(Method, Method, SelectedTestOutcome.Passed), Assert.Single(evidence.Results));
        Assert.Contains(output.Lines, l => l.Kind == "test-impact-evidence");
    }

    [Fact]
    public async Task Incomplete_match_retries_original_scope_once_and_never_accepts_zero_tests()
    {
        var commands = new Commands(_ => (0, SelectedTestExecutionTests.Trx([])));
        var error = await Assert.ThrowsAsync<StepFailedException>(() => Check(commands).CheckAsync(Context(), new(1, []), new FakeAttemptServices(), default));
        Assert.Contains("no usable", error.Message);
        Assert.Equal(2, commands.Calls.Count);
        Assert.DoesNotContain("--filter", commands.Calls[1].Args);
    }

    [Fact]
    public async Task Tool_failure_is_not_coding_feedback_but_an_actual_assertion_failure_is()
    {
        var broken = new Commands(_ => (1, null));
        var ex = await Assert.ThrowsAsync<StepFailedException>(() => Check(broken).CheckAsync(Context(), new(1, []), new FakeAttemptServices(), default));
        Assert.Contains("runner diagnostic", ex.Message);
        Assert.Single(broken.Calls);
        var red = new Commands(_ => (1, Trx(outcome: "Failed")));
        var feedback = await Check(red).CheckAsync(Context(), new(1, []), new FakeAttemptServices(), default);
        Assert.Equal("exit-code", feedback!.Reason);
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
        var commands = new Commands(_ => (1, null), line, timedOut);
        var check = Check(commands).CheckAsync(Context(), new(1, []), new FakeAttemptServices(), default);
        if (actionable)
        {
            var feedback = await check;
            Assert.Equal("exit-code", feedback!.Reason);
            Assert.Contains(line.Split(": error ")[1].Split(':')[0], feedback.Details);
        }
        else Assert.Contains("trustworthy results", (await Assert.ThrowsAsync<StepFailedException>(() => check)).Message);
        Assert.Single(commands.Calls);
    }

    [Theory]
    [InlineData("src/Unchecked.cs")]
    [InlineData("Directory.Build.props")]
    public void Ambiguous_impact_uses_full_scope(string path) => Assert.Empty(TaskTestSelection.Classes(Root, Command.Args[1], [path]));

    [Fact]
    public void Source_only_change_finds_a_consumer_in_a_differently_named_fixture()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            File.WriteAllText(Path.Combine(dir.FullName, "ConsumerTests.cs"), "await new ChangedService().RunAsync();");
            Assert.Equal(["ConsumerTests"], TaskTestSelection.Classes(root.FullName, Command.Args[1], ["src/ChangedService.cs"]));
            Assert.Empty(TaskTestSelection.Classes(root.FullName, Command.Args[1], ["src/ChangedService.cs", "Directory.Build.props"]));
        }
        finally { root.Delete(true); }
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

    [Fact]
    public void Existing_filters_and_custom_settings_are_not_rewritten()
    {
        Assert.Null(TaskTestSelection.Target(Command with { Args = [.. Command.Args, "--filter", "Category=unit"] }));
        Assert.Null(TaskTestSelection.Target(Command with { Args = [.. Command.Args, "--settings", "ci.runsettings"] }));
        Assert.Equal("App.slnx", TaskTestSelection.Target(Command with { Args = ["test", "App.slnx", "-c", "Release"] }));
        Assert.Equal(["ConsumerTests"], TaskTestSelection.Classes(Root, "App.slnx", ["tests/App.Tests/ConsumerTests.More.cs"]));
    }

    [Fact]
    public async Task Full_fallback_preserves_actual_theory_cases_in_output_and_review_prompt()
    {
        const string method = "App.Tests.ConsumerTests.InvalidUntil";
        const string caseName = "App.Tests.ConsumerTests.InvalidUntil(since: valid, until: impossible)";
        var xml = System.Xml.Linq.XDocument.Parse(Trx(method));
        xml.Descendants().Single(e => e.Name.LocalName == "UnitTestResult").SetAttributeValue("testName", caseName);
        var commands = new Commands(_ => (0, xml.ToString()));
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", Root);
        var context = new RunContext(run with { FinalVerificationEnrolled = true }, Root)
        {
            Workspace = new(Root, Root, "branch", Root, "gitdir: fake"), TaskNumber = 1
        };
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [["src/Metrics.razor", "tests/App.Tests/ConsumerTests.cs"]] };
        var output = new FakeAttemptServices();
        Assert.Null(await FixtureCheck(Command, workspace, commands).CheckAsync(context, new(1, []), output, default));
        Assert.DoesNotContain("--filter", Assert.Single(commands.Calls).Args);
        var evidence = Assert.Single(context.TaskTestEvidence);
        Assert.Equal("full configured scope", evidence.Scope);
        Assert.Equal(caseName, Assert.Single(evidence.Results).TestName);
        using var durable = System.Text.Json.JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
        Assert.Equal(caseName, durable.RootElement.GetProperty("results")[0].GetProperty("testName").GetString());
        Assert.Equal("Passed", durable.RootElement.GetProperty("results")[0].GetProperty("outcome").GetString());
        var services = new EvidenceReviewServices();
        Assert.Null(await new ReviewCheck(store, workspace, []).CheckAsync(context, new(1, []), services, default));
        Assert.Contains(caseName, services.Prompt);
        Assert.Contains("full configured scope", services.Prompt);
        Assert.Contains("Passed", services.Prompt);
        Assert.Contains("inspect the test assertions", services.Prompt);
    }

    [Fact]
    public async Task Added_fixture_forces_first_request_to_full_scope_and_reaches_review()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            var file = Path.Combine(dir.FullName, "ConsumerTests.cs");
            File.WriteAllText(file, "namespace App.Tests; class ConsumerTests {} ");
            var store = new InMemoryRunStore();
            var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", root.FullName);
            var context = new RunContext(run with { FinalVerificationEnrolled = true }, root.FullName)
            { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["tests/App.Tests/ConsumerTests.cs"]] };
            var first = new Commands(_ => (0, Trx()));
            Assert.Null(await FixtureCheck(Command, workspace, first).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.Contains("--filter", Assert.Single(first.Calls).Args);
            context.TaskTestEvidence.Clear();
            File.WriteAllText(file, "namespace App.Tests; class ConsumerTests {} class OtherTests {} ");
            const string method = "App.Tests.OtherTests.Theory";
            const string caseName = "App.Tests.OtherTests.Theory(value: 42)";
            var xml = System.Xml.Linq.XDocument.Parse(SelectedTestExecutionTests.Trx([(Method, "Passed"), (method, "Passed")]));
            xml.Descendants().Where(e => e.Name.LocalName == "UnitTestResult").Last().SetAttributeValue("testName", caseName);
            var runner = new ScopeSensitiveCommands(xml.ToString());
            var configured = Command with { Args = [.. Command.Args, "-c", "Release", "--nologo"], TimeoutMinutes = 7, Env = new() { ["CF_TEST"] = "value" } };
            var output = new FakeAttemptServices();
            Assert.Null(await FixtureCheck(configured, workspace, runner).CheckAsync(context, new(2, []), output, default));
            var request = Assert.Single(runner.Calls);
            Assert.Equal(configured.Command, request.FileName);
            Assert.Equal(root.FullName, request.WorkingDirectory);
            Assert.Equal(TimeSpan.FromMinutes(7), request.Timeout);
            Assert.Equal("value", request.Env!["CF_TEST"]);
            Assert.Equal(configured.Args, request.Args.Take(configured.Args.Count));
            Assert.Equal(new[] { "--results-directory", "--logger", "trx;LogFilePrefix=task" }, request.Args.Skip(configured.Args.Count).Where((_, i) => i != 1));
            using var durable = System.Text.Json.JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
            var durableRow = durable.RootElement.GetProperty("results").EnumerateArray().Single(r => r.GetProperty("method").GetString() == method);
            Assert.Equal(caseName, durableRow.GetProperty("testName").GetString());
            Assert.Equal("Passed", durableRow.GetProperty("outcome").GetString());
            var services = new EvidenceReviewServices();
            Assert.Null(await new ReviewCheck(store, workspace, []).CheckAsync(context, new(2, []), services, default));
            var block = services.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0];
            using var review = System.Text.Json.JsonDocument.Parse(block);
            var reviewRow = review.RootElement[0].GetProperty("results").EnumerateArray().Single(r => r.GetProperty("method").GetString() == method);
            Assert.Equal(caseName, reviewRow.GetProperty("testName").GetString());
            Assert.Equal("Passed", reviewRow.GetProperty("outcome").GetString());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Unsafe_fixture_still_rejects_failures_and_worktree_mutation()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            File.WriteAllText(Path.Combine(dir.FullName, "ConsumerTests.cs"), "class ConsumerTests {} class OtherTests {}");
            RunContext MakeContext() => new(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root.FullName, FinalVerificationEnrolled: true), root.FullName)
                { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["tests/App.Tests/ConsumerTests.cs"]] };
            var context = MakeContext();
            var failure = new Commands(_ => (1, Trx(outcome: "Failed")));
            Assert.NotNull(await FixtureCheck(Command, workspace, failure).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.DoesNotContain("--filter", Assert.Single(failure.Calls).Args);
            Assert.Empty(context.TaskTestEvidence);
            context = MakeContext();
            var skipped = new Commands(_ => (0, Trx(outcome: "NotExecuted")));
            var skippedError = await Assert.ThrowsAsync<StepFailedException>(() => FixtureCheck(Command, workspace, skipped).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.Contains("no usable", skippedError.Message);
            Assert.DoesNotContain("--filter", Assert.Single(skipped.Calls).Args);
            Assert.Empty(context.TaskTestEvidence);
            context = MakeContext();
            var mutation = new Commands(_ => { workspace.Diff = "changed"; return (0, Trx()); });
            await Assert.ThrowsAsync<StepFailedException>(() => FixtureCheck(Command, workspace, mutation).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.Empty(context.TaskTestEvidence);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Unsafe_fixture_decisions_dominate_other_changes_and_limit_review_explicitly()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("tests/App.Tests");
            File.WriteAllText(Path.Combine(dir.FullName, "GoodTests.cs"), "class GoodTests {}");
            File.WriteAllText(Path.Combine(dir.FullName, "BadTests.cs"), "class BadTests {} class OtherTests {}");
            string good = "tests/App.Tests/GoodTests.cs", bad = "tests/App.Tests/BadTests.cs";
            foreach (var paths in new[] { new[] { good, bad }, new[] { bad, good }, new[] { "Directory.Build.props", bad } })
            {
                var decision = TaskTestSelection.Evaluate(root.FullName, Command.Args[1], paths);
                Assert.Empty(decision.Classes);
                Assert.Contains("BadTests.cs", decision.FallbackReason);
            }
            var unusual = Path.Combine(dir.FullName, "InvoiceScenarios.cs");
            File.WriteAllText(unusual, "class InvoiceScenarios { [Fact] public void Smoke() {} }");
            var matchingReason = TaskTestSelection.Evaluate(root.FullName, Command.Args[1], ["tests/App.Tests/InvoiceScenarios.cs"]).FallbackReason;
            Assert.Contains("filename outside *Tests convention", matchingReason);
            Assert.DoesNotContain("Different", matchingReason);
            File.WriteAllText(unusual, "class AnotherFixture {} ");
            var mismatchReason = TaskTestSelection.Evaluate(root.FullName, Command.Args[1], ["tests/App.Tests/InvoiceScenarios.cs"]).FallbackReason;
            Assert.Contains("filename outside *Tests convention", mismatchReason);
            Assert.Contains("Different", mismatchReason);
            var rows = Enumerable.Range(0, 100).Select(i => new SelectedTestActual("App.OtherTests.Theory", new string('x', 1000) + i, SelectedTestOutcome.Passed)).ToArray();
            var full = new TaskTestVerificationEvidence("tests", "full configured scope", [], rows) { FallbackReason = "unknown" };
            var review = full.ForReview([]);
            Assert.True(review.EvidenceLimited);
            Assert.True(review.OmittedPotentiallyRelevantResults > 0);
            Assert.Equal(rows.Length, review.Results.Count + review.OmittedPotentiallyRelevantResults);
            Assert.Equal(rows.Length, full.Results.Count);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Review_projection_prioritizes_known_fixtures_and_labels_unknown_limits()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", Root);
        var context = new RunContext(run, Root) { Workspace = new(Root, Root, "branch", Root, "gitdir: fake"), TaskNumber = 1 };
        var unrelated = Enumerable.Range(0, 100).Select(i => new SelectedTestActual("App.UnrelatedTests.One", new string('x', 1000) + i, SelectedTestOutcome.Passed));
        var other = new SelectedTestActual("App.Container+OtherTests.Theory", "Theory(value: 42)", SelectedTestOutcome.Passed);
        var failed = new SelectedTestActual("App.UnrelatedTests.Fail", "Fail", SelectedTestOutcome.Failed);
        var rows = unrelated.Concat([other, failed]).ToArray();
        context.TaskTestEvidence.Add(new("tests", "full configured scope", [], rows) { FallbackReason = "unsafe", ReviewFixtures = Enumerable.Range(0, 10000).Select(i => "Helper" + i).Append("OtherTests").ToArray() });
        context.TaskTestEvidence.Add(new("tests", "full configured scope", [], rows) { FallbackReason = "unknown" });
        context.TaskTestEvidence.Add(new("tests2", "full configured scope", [], rows) { FallbackReason = "unknown" });
        var services = new EvidenceReviewServices();
        Assert.Null(await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new(1, []), services, default));
        var block = services.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0];
        using var json = System.Text.Json.JsonDocument.Parse(block);
        var known = json.RootElement[0];
        Assert.True(known.GetRawText().Length < 48000);
        Assert.False(known.TryGetProperty("reviewFixtures", out _));
        Assert.Equal(0, known.GetProperty("omittedResults").GetInt32());
        Assert.True(known.GetProperty("evidenceLimited").GetBoolean());
        Assert.Equal(rows.Length, known.GetProperty("results").GetArrayLength() + known.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Contains(known.GetProperty("results").EnumerateArray(), r => r.GetProperty("method").GetString() == other.Method && r.GetProperty("testName").GetString() == other.TestName && r.GetProperty("outcome").GetString() == "Passed");
        Assert.Contains(known.GetProperty("results").EnumerateArray(), r => r.GetProperty("method").GetString() == failed.Method && r.GetProperty("outcome").GetString() == "Failed");
        var unknown = json.RootElement[1];
        Assert.True(unknown.GetProperty("evidenceLimited").GetBoolean());
        Assert.True(unknown.GetProperty("omittedPotentiallyRelevantResults").GetInt32() > 0);
        Assert.Equal(0, unknown.GetProperty("omittedResults").GetInt32());
        var third = json.RootElement[2];
        Assert.True(third.GetProperty("evidenceLimited").GetBoolean());
        Assert.Equal(rows.Length, third.GetProperty("results").GetArrayLength() + third.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Equal(rows.Length, context.TaskTestEvidence[2].Results.Count);
        Assert.True(block.Length < 49000);
    }

    [Fact]
    public async Task Oversized_fallback_summaries_are_aggregated_in_review()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", Root);
        var context = new RunContext(run, Root) { Workspace = new(Root, Root, "branch", Root, "gitdir: fake"), TaskNumber = 1 };
        var reason = string.Join(", ", Enumerable.Range(0, 16).Select(i => new string('界', 180) + "/Fixture" + i + ".cs"));
        var row = new SelectedTestActual("App.FixtureCases.Theory", "Theory(value: 42)", SelectedTestOutcome.Passed);
        var unrelated = new SelectedTestActual("App.UnrelatedTests.One", "One", SelectedTestOutcome.Passed);
        for (var i = 0; i < 3; i++)
            context.TaskTestEvidence.Add(new("tests" + i, "full configured scope", [], [row, unrelated])
                { FallbackReason = reason, ReviewFixtures = ["FixtureCases"] });
        var services = new EvidenceReviewServices();
        Assert.Null(await new ReviewCheck(store, new FakeWorkspaceProvider(), []).CheckAsync(context, new(1, []), services, default));
        var block = services.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0];
        Assert.True(block.Length < 48000);
        using var json = System.Text.Json.JsonDocument.Parse(block);
        var summary = json.RootElement[0];
        Assert.Equal(1, json.RootElement.GetArrayLength());
        Assert.True(summary.GetProperty("evidenceLimited").GetBoolean());
        Assert.Equal(3, summary.GetProperty("omittedCommands").GetInt32());
        Assert.Equal(6, summary.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Equal(0, summary.GetProperty("omittedResults").GetInt32());
        Assert.All(context.TaskTestEvidence, e => { Assert.Equal(reason, e.FallbackReason); Assert.Equal(new[] { row, unrelated }, e.Results); });
    }

    [Theory]
    [InlineData("tests/App.Tests/App.Tests.csproj")]
    [InlineData("App.slnx")]
    public async Task Partial_file_dispatches_unfiltered_configured_scope(string target)
    {
        var commands = new Commands(_ => (0, Trx()));
        var context = Context();
        var workspace = new FakeWorkspaceProvider { ChangedFiles = [["tests/App.Tests/ConsumerTests.More.cs"]] };
        Assert.Null(await FixtureCheck(Command with { Args = ["test", target] }, workspace, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
        var request = Assert.Single(commands.Calls);
        Assert.Equal(target, request.Args[1]);
        Assert.DoesNotContain("--filter", request.Args);
        var evidence = Assert.Single(context.TaskTestEvidence);
        Assert.Equal("full configured scope", evidence.Scope);
        Assert.Contains("unchecked partial parts", evidence.FallbackReason);
    }

    [Theory]
    [InlineData("App.slnx")]
    [InlineData("tests/App.Tests/App.Tests.csproj")]
    public async Task Outside_fixture_vetoes_first_dispatched_filter(string target)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var conventional = root.CreateSubdirectory("tests/App.Tests");
            var outside = root.CreateSubdirectory("qa/Unit");
            File.WriteAllText(Path.Combine(conventional.FullName, "ConsumerTests.cs"), "class ConsumerTests {}");
            File.WriteAllText(Path.Combine(outside.FullName, "FixtureCases.cs"), "class InvoiceScenarios { [Fact] public void Test() {} }");
            var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root.FullName, FinalVerificationEnrolled: true), root.FullName)
                { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["tests/App.Tests/ConsumerTests.cs", "qa/Unit/FixtureCases.cs"]] };
            var commands = new ScopeSensitiveCommands(SelectedTestExecutionTests.Trx([(Method, "Passed"), ("InvoiceScenarios.Test", "Passed")]));
            Assert.Null(await FixtureCheck(Command with { Args = ["test", target] }, workspace, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.DoesNotContain("--filter", Assert.Single(commands.Calls).Args);
            Assert.Contains(Assert.Single(context.TaskTestEvidence).Results, r => r.Method == "InvoiceScenarios.Test");
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("solution", "qa/Unit")]
    [InlineData("linked", "qa/Unit")]
    [InlineData("root", "qa/Unit")]
    [InlineData("solution", "src/Qa")]
    [InlineData("linked", "src/Qa")]
    [InlineData("root", "src/Qa")]
    public async Task Nonconventional_partial_helper_forces_full_scope_and_theory_reaches_review(string layout, string folder)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var conventional = layout == "root" ? root : root.CreateSubdirectory("tests/App.Tests");
            var qa = root.CreateSubdirectory(folder);
            File.WriteAllText(Path.Combine(conventional.FullName, "ConsumerTests.cs"), "namespace App.Tests; class ConsumerTests {} ");
            File.WriteAllText(Path.Combine(qa.FullName, "FixtureCases.cs"), "public partial class FixtureCases { int Helper() => 42; }");
            File.WriteAllText(Path.Combine(qa.FullName, "FixtureCases.More.cs"), "public partial class FixtureCases { public class NestedCases { [Theory] [InlineData(42)] public void Theory(int value) { Assert.Equal(value, new FixtureCases().Helper()); } } }");
            File.WriteAllText(Path.Combine(qa.FullName, "Qa.csproj"), "<Project />");
            var linkedPattern = Path.GetRelativePath(conventional.FullName, Path.Combine(qa.FullName, "FixtureCases*.cs")).Replace('\\', '/');
            File.WriteAllText(Path.Combine(conventional.FullName, "App.Tests.csproj"), $"<Project><ItemGroup><Compile Include=\"{linkedPattern}\" /></ItemGroup></Project>");
            var relativeProject = Path.GetRelativePath(root.FullName, Path.Combine(conventional.FullName, "App.Tests.csproj")).Replace('\\', '/');
            File.WriteAllText(Path.Combine(root.FullName, "App.slnx"), $"<Solution><Project Path=\"{relativeProject}\" /><Project Path=\"{folder}/Qa.csproj\" /></Solution>");
            if (layout == "root") File.WriteAllText(Path.Combine(root.FullName, "FixtureCasesTests.cs"), "class FixtureCasesTests {} ");
            var target = layout == "solution" ? "App.slnx" : layout == "linked" ? "tests/App.Tests/App.Tests.csproj" : "App.Tests.csproj";
            var changed = layout == "root" ? "ConsumerTests.cs" : "tests/App.Tests/ConsumerTests.cs";
            var store = new InMemoryRunStore();
            var run = await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", root.FullName);
            var context = new RunContext(run with { FinalVerificationEnrolled = true }, root.FullName)
            { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [[changed, folder + "/FixtureCases.cs"]] };
            const string method = "Qa.Unit.FixtureCases+NestedCases.Theory";
            const string caseName = "Qa.Unit.FixtureCases+NestedCases.Theory(value: 42)";
            var xml = System.Xml.Linq.XDocument.Parse(SelectedTestExecutionTests.Trx([(Method, "Passed"), (method, "Passed")]));
            xml.Descendants().Where(e => e.Name.LocalName == "UnitTestResult").Last().SetAttributeValue("testName", caseName);
            var subset = layout == "root" ? SelectedTestExecutionTests.Trx([(Method, "Passed"), ("App.Tests.FixtureCasesTests.Works", "Passed")]) : Trx();
            var commands = new ScopeSensitiveCommands(xml.ToString(), subset);
            var output = new FakeAttemptServices();
            Assert.Null(await FixtureCheck(Command with { Args = ["test", target] }, workspace, commands).CheckAsync(context, new(1, []), output, default));
            Assert.DoesNotContain("--filter", Assert.Single(commands.Calls).Args);
            var evidence = Assert.Single(context.TaskTestEvidence);
            Assert.Equal("full configured scope", evidence.Scope);
            Assert.Contains("FixtureCases.cs", evidence.FallbackReason);
            Assert.Contains("nonconventional partial may contain tests in another file", evidence.FallbackReason);
            Assert.Contains(evidence.Results, r => r.Method == method && r.TestName == caseName && r.Outcome == SelectedTestOutcome.Passed);
            using var durable = System.Text.Json.JsonDocument.Parse(Assert.Single(output.Lines, l => l.Kind == "test-impact-evidence").Text);
            Assert.Contains("nonconventional partial may contain tests in another file", durable.RootElement.GetProperty("fallbackReason").GetString());
            Assert.Contains(durable.RootElement.GetProperty("results").EnumerateArray(), r => r.GetProperty("method").GetString() == method && r.GetProperty("testName").GetString() == caseName && r.GetProperty("outcome").GetString() == "Passed");
            var services = new EvidenceReviewServices();
            Assert.Null(await new ReviewCheck(store, workspace, []).CheckAsync(context, new(1, []), services, default));
            var block = services.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0];
            using var review = System.Text.Json.JsonDocument.Parse(block);
            Assert.Contains(review.RootElement[0].GetProperty("results").EnumerateArray(), r => r.GetProperty("method").GetString() == method && r.GetProperty("testName").GetString() == caseName && r.GetProperty("outcome").GetString() == "Passed");
            Assert.Equal(0, review.RootElement[0].GetProperty("omittedResults").GetInt32());
            Assert.False(review.RootElement[0].GetProperty("evidenceLimited").GetBoolean());
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task Root_project_nonconventional_fixture_vetoes_first_request()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "ConsumerTests.cs"), "class ConsumerTests {}");
            File.WriteAllText(Path.Combine(root.FullName, "FixtureCases.cs"), "class OtherTests {}");
            File.WriteAllText(Path.Combine(root.FullName, "FixtureCasesTests.cs"), "class FixtureCasesTests {}");
            var context = new RunContext(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: root.FullName, FinalVerificationEnrolled: true), root.FullName)
                { Workspace = new(root.FullName, root.FullName, "branch", root.FullName, "gitdir: fake"), TaskNumber = 1 };
            var workspace = new FakeWorkspaceProvider { ChangedFiles = [["ConsumerTests.cs", "FixtureCases.cs"]] };
            var commands = new Commands(_ => (0, Trx()));
            Assert.Null(await FixtureCheck(Command with { Args = ["test", "App.Tests.csproj"] }, workspace, commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
            Assert.DoesNotContain("--filter", Assert.Single(commands.Calls).Args);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Outside_fixture_vetoes_selection_and_root_project_keeps_source_pairing()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var conventional = root.CreateSubdirectory("tests/Smoke.Tests");
            var outside = root.CreateSubdirectory("tests/Unit");
            File.WriteAllText(Path.Combine(conventional.FullName, "SmokeTests.cs"), "class SmokeTests {}");
            File.WriteAllText(Path.Combine(outside.FullName, "ConsumerTests.cs"), "class ConsumerTests {} class OtherTests {}");
            foreach (var target in new[] { "App.slnx", "tests/Smoke.Tests/Smoke.Tests.csproj" })
                foreach (var paths in new[] { new[] { "tests/Smoke.Tests/SmokeTests.cs", "tests/Unit/ConsumerTests.cs" }, new[] { "tests/Unit/ConsumerTests.cs", "tests/Smoke.Tests/SmokeTests.cs" } })
                    Assert.Empty(TaskTestSelection.Evaluate(root.FullName, target, paths).Classes);
            var src = root.CreateSubdirectory("src");
            File.WriteAllText(Path.Combine(src.FullName, "App.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(src.FullName, "Product.cs"), "class Product {}");
            File.WriteAllText(Path.Combine(src.FullName, "LoadTests.cs"), "class LoadTests {}");
            File.WriteAllText(Path.Combine(root.FullName, "ProductTests.cs"), "class ProductTests {}");
            Assert.Equal(new[] { "ProductTests" }, TaskTestSelection.Evaluate(root.FullName, "App.Tests.csproj", ["src/Product.cs"], Inputs.Ownership(root.FullName)).Classes);
            File.WriteAllText(Path.Combine(conventional.FullName, "LoadTestsTests.cs"), "class LoadTestsTests {}");
            Assert.Equal(new[] { "LoadTestsTests" }, TaskTestSelection.Evaluate(root.FullName, "tests/Smoke.Tests/Smoke.Tests.csproj", ["src/LoadTests.cs"], Inputs.Ownership(root.FullName)).Classes);
            File.WriteAllText(Path.Combine(root.FullName, "FixtureCases.cs"), "class OtherTests {}");
            Assert.Empty(TaskTestSelection.Evaluate(root.FullName, "App.Tests.csproj", ["ProductTests.cs", "FixtureCases.cs"]).Classes);
            var decision = TaskTestSelection.Evaluate(root.FullName, "App.slnx", ["tests/Smoke.Tests/SmokeTests.cs", "tests/Unit/ConsumerTests.cs"]);
            Assert.Contains("OtherTests", decision.ReviewFixtures!);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Support_source_uses_consumer_lookup_through_decision()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var tests = root.CreateSubdirectory("tests/App.Tests");
            var support = root.CreateSubdirectory("tests/Support");
            File.WriteAllText(Path.Combine(support.FullName, "Support.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(support.FullName, "TestClock.cs"), "class TestClock {}");
            File.WriteAllText(Path.Combine(tests.FullName, "ConsumerTests.cs"), "class ConsumerTests { TestClock clock; }");
            Assert.Equal(new[] { "ConsumerTests" }, TaskTestSelection.Evaluate(root.FullName, Command.Args[1], ["tests/Support/TestClock.cs"], Inputs.Ownership(root.FullName)).Classes);
        }
        finally { root.Delete(true); }
    }

    private sealed class ScopeSensitiveCommands(string fullTrx, string? selectedTrx = null) : ICommandRunner
    {
        public List<CommandRequest> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Calls.Add(request);
            var args = request.Args.ToList();
            File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"), args.Contains("--filter") ? selectedTrx ?? Trx() : fullTrx);
            return Task.FromResult(new CommandResult(0, false, TimeSpan.FromSeconds(1)));
        }
    }

    private sealed class EvidenceReviewServices : IAttemptServices
    {
        public string Prompt { get; private set; } = "";
        public Task WriteAsync(string kind, string text) => Task.CompletedTask;
        public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
            IReadOnlyList<string> notes, CancellationToken ct)
        {
            Prompt = prompt;
            return Task.FromResult(new CheckAgentRun(1, "{\"summary\":\"fine\",\"findings\":[]}", []));
        }
    }

    [Fact]
    public async Task Fallback_discards_incomplete_invocation_rows_from_review_evidence()
    {
        var commands = new Commands(i => (0, i == 0 ? Trx("Other.Tests.UnrelatedTests.One") : Trx()));
        var context = Context();
        Assert.Null(await Check(commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
        Assert.Equal(2, commands.Calls.Count);
        var evidence = Assert.Single(context.TaskTestEvidence);
        Assert.Equal("full configured scope", evidence.Scope);
        Assert.Equal(Method, Assert.Single(evidence.Results).Method);
    }

    [Fact]
    public async Task Failed_checks_do_not_publish_success_evidence_to_review()
    {
        var context = Context();
        var commands = new Commands(_ => (1, Trx(outcome: "Failed")));
        Assert.NotNull(await Check(commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
        Assert.Empty(context.TaskTestEvidence);
    }

    [Fact]
    public void Review_evidence_keeps_changed_partial_fixture_cases_and_nonpasses_with_explicit_omissions()
    {
        var rows = new SelectedTestActual[]
        {
            new(Method, Method + "(case: 1)", SelectedTestOutcome.Passed),
            new(Method, Method + "(case: 2)", SelectedTestOutcome.Passed),
            new("Other.Tests.SlowTests.One", "unrelated pass", SelectedTestOutcome.Passed),
            new("Other.Tests.SlowTests.Two", "unrelated skip", SelectedTestOutcome.Skipped)
        };
        var full = new TaskTestVerificationEvidence("tests", "full configured scope", [], rows);
        var review = full.ForReview([@"tests\App.Tests\ConsumerTests.More.cs"]);
        Assert.Equal(3, review.Results.Count);
        Assert.Equal(1, review.OmittedResults);
        Assert.Equal(4, full.Results.Count);
        Assert.DoesNotContain(review.Results, r => r.TestName == "unrelated pass");
    }

    [Fact]
    public async Task No_selection_without_final_enrollment()
    {
        var context = Context();
        context.Run = context.Run with { FinalVerificationEnrolled = false };
        var commands = new Commands(_ => (0, null));
        await Assert.ThrowsAsync<StepFailedException>(() => Check(commands).CheckAsync(context, new(1, []), new FakeAttemptServices(), default));
        Assert.Empty(commands.Calls);
    }
}
