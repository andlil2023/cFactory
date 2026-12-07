using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TestImpactTests
{
    private static readonly VerifyCommand Command = new() { Name = "tests", Command = "dotnet", Args = ["test", "tests/App.Tests/App.Tests.csproj"] };
    private static readonly string Root = Path.GetTempPath();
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

    private const string Method = "App.Tests.ConsumerTests.Dependency";
    private static string Trx(string method = Method, string outcome = "Passed") => SelectedTestExecutionTests.Trx([(method, outcome)]);
    private static TestImpactCheck Check(Commands commands) => new(Command,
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
    [InlineData("ConsumerTests.cs", "class ConsumerTests { string s = $\"class OtherTests\"; }", FixtureIdentificationKind.Unknown, "")]
    [InlineData("ConsumerTests.cs", "#if TEST\nclass ConsumerTests {}\n#endif", FixtureIdentificationKind.Unknown, "")]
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
        Assert.Null(await new TestImpactCheck(Command, workspace, commands).CheckAsync(context, new(1, []), output, default));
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
