using System.Text.Json;
using System.Xml.Linq;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed partial class TestImpactTests
{
    private sealed class RepairFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("cf-repair-");
        public RunContext Context { get; }
        public FakeWorkspaceProvider Workspace { get; } = new();
        public FakeAttemptServices Output { get; } = new();
        public string ReviewBlock { get; private set; } = "";
        public RepairFixture()
        {
            Context = new(new Run(1, "pbi:1", "title", PbiSnapshot.Create("AC1"), RunState.Running, null,
                DateTimeOffset.UtcNow, null, null, Repo: "r", RepoPath: Root.FullName, FinalVerificationEnrolled: true), Root.FullName)
            { Workspace = new(Root.FullName, Root.FullName, "branch", Root.FullName, "gitdir: fake"), TaskNumber = 1 };
        }
        public void Write(string path, string source)
        {
            var full = Path.Combine(Root.FullName, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, source);
        }
        public void Change(params string[] paths) => Workspace.ChangedFiles = [paths];
        public Task<AttemptFeedback?> Check(ICommandRunner runner, VerifyCommand? command = null) =>
            FixtureCheck(command ?? Command, Workspace, runner).CheckAsync(Context, new(1, []), Output, default);
        public async Task<JsonDocument> Review(Review? previous = null)
        {
            var store = new InMemoryRunStore();
            await store.AddRunAsync("pbi:1", "title", PbiSnapshot.Create("AC1"), "r", Root.FullName);
            if (previous is not null) await store.AddReviewAsync(1, previous);
            var services = new EvidenceReviewServices();
            Assert.Null(await new ReviewCheck(store, Workspace, []).CheckAsync(Context, new(1, []), services, default));
            var block = services.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0].Trim();
            Assert.True(block.Length <= TaskTestEvidenceFormatter.MaxCharacters);
            ReviewBlock = block;
            return JsonDocument.Parse(block);
        }
        public JsonDocument Durable() => JsonDocument.Parse(Output.Lines.Last(l => l.Kind == "test-impact-evidence").Text);
        public void Dispose() => Root.Delete(true);
    }

    private sealed class RoutedCommands(Func<CommandRequest, (int Exit, string Trx)> answer) : ICommandRunner
    {
        public List<CommandRequest> Calls { get; } = [];
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Calls.Add(request);
            var (exit, trx) = answer(request);
            var args = request.Args.ToList();
            File.WriteAllText(Path.Combine(args[args.IndexOf("--results-directory") + 1], "task.trx"), trx);
            return Task.FromResult(new CommandResult(exit, false, TimeSpan.FromSeconds(1)));
        }
    }

    private static string ActualTrx(params SelectedTestActual[] rows)
    {
        var xml = XDocument.Parse(SelectedTestExecutionTests.Trx(rows.Select(r => (r.Method,
            r.Outcome == SelectedTestOutcome.Skipped ? "NotExecuted" : r.Outcome.ToString()))));
        var results = xml.Descendants().Where(e => e.Name.LocalName == "UnitTestResult").ToArray();
        for (var i = 0; i < rows.Length; i++) results[i].SetAttributeValue("testName", rows[i].TestName);
        return xml.ToString();
    }

    private static void AssertRow(JsonElement rows, SelectedTestActual row) => Assert.Contains(rows.EnumerateArray(), r =>
        r.GetProperty("method").GetString() == row.Method && r.GetProperty("testName").GetString() == row.TestName &&
        r.GetProperty("outcome").GetString() == row.Outcome.ToString());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repair_request_prioritizes_named_runtime_cases_in_broad_partial_fixture(bool fullyQualified)
    {
        using var f = new RepairFixture();
        f.Change("tests/Core.Tests/RunSchedulerReplanTests.cs");
        const string method = "App.Tests.RunSchedulerTests.Review_exhaustion_uses_post_verification_paths_for_replan";
        var noise = Enumerable.Range(0, 3000).Select(i => new SelectedTestActual(
            "App.Tests.RunSchedulerTests.Noise", $"Noise({i})", SelectedTestOutcome.Passed));
        SelectedTestActual[] cases = [new(method, "Review_exhaustion(case: false)", SelectedTestOutcome.Passed),
            new(method, "Review_exhaustion(case: true)", SelectedTestOutcome.Passed)];
        var rows = noise.Concat(cases).ToArray();
        f.Context.TaskTestEvidence.Add(new("test", "affected projects", [], rows)
            { FallbackReason = "partial fixture", ReviewFixtures = ["RunSchedulerTests"] });
        var reference = fullyQualified ? method : method[(method.LastIndexOf('.') + 1)..];
        var previous = new Review(1, 41, false, "Missing evidence", [],
            [new(RuleSeverity.Must, null, "tests/Core.Tests/RunSchedulerReplanTests.cs", 140,
                $"Supply the outcome for {reference}.", "Do not add a duplicate test.")], Task: 1);
        using var review = await f.Review(previous);
        var command = review.RootElement[0];
        var shown = command.GetProperty("results");
        foreach (var row in cases) AssertRow(shown, row);
        Assert.Equal(cases, shown.EnumerateArray().Take(2).Select(r =>
            r.Deserialize<SelectedTestActual>(TaskTestVerificationEvidence.Json)!));
        Assert.True(command.GetProperty("evidenceLimited").GetBoolean());
        Assert.Equal(rows.Length - shown.GetArrayLength(), command.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Equal(rows.Length, f.Context.TaskTestEvidence.Single().Results.Count);
    }

    private const string DeclarationFixture = "tests/Core.Tests/SharedReplanTests.cs";
    private const string DeclarationSource = "namespace Ns; partial class SharedTests { void Late_fact() {} void Late_theory(int value) {} }";

    private static SelectedTestActual[] DeclarationRows(bool includeFailure = false)
    {
        var noise = Enumerable.Range(0, 3000).Select(i => new SelectedTestActual(
            "Ns.SharedTests.Noise", $"Noise({i})", SelectedTestOutcome.Passed));
        SelectedTestActual[] late = [new("Ns.SharedTests.Late_fact", "Late_fact", SelectedTestOutcome.Passed),
            new("Ns.SharedTests.Late_theory", "Late_theory(value: 1)", SelectedTestOutcome.Passed),
            new("Ns.SharedTests.Late_theory", "Late_theory(value: 2)", SelectedTestOutcome.Passed)];
        return noise.Concat(late).Concat(includeFailure
            ? [new SelectedTestActual("Ns.UnrelatedTests.Failure", "Failure", SelectedTestOutcome.Failed)] : []).ToArray();
    }

    private static void AddDeclarationEvidence(RepairFixture f, SelectedTestActual[] rows) =>
        f.Context.TaskTestEvidence.Add(new("test", "configured", [], rows)
            { FallbackReason = "partial fixture", ReviewFixtures = ["SharedTests"] });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task First_review_promotes_declared_cases_from_changed_or_requested_files(bool requested, bool failure)
    {
        using var f = new RepairFixture();
        f.Write(DeclarationFixture, DeclarationSource);
        if (requested)
        {
            var task = new PlanTask(1, 1, "review", "", ["AC1"], [],
                Evidence: new("AC1", "fixture", "outcomes") { FixtureFiles = [DeclarationFixture] });
            f.Context.Scope = new(task, 1, 1, [task], null);
        }
        else f.Change(DeclarationFixture);
        var rows = DeclarationRows(failure);
        AddDeclarationEvidence(f, rows);
        using var review = await f.Review();
        var command = review.RootElement[0];
        var shown = command.GetProperty("results");
        foreach (var row in rows.Where(r => !r.Method.EndsWith(".Noise", StringComparison.Ordinal))) AssertRow(shown, row);
        if (failure) Assert.Equal("Failed", shown[0].GetProperty("outcome").GetString());
        Assert.True(f.ReviewBlock.Length <= 48_000);
        Assert.True(command.GetProperty("evidenceLimited").GetBoolean());
        Assert.Equal(rows.Length - shown.GetArrayLength(), command.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Equal(rows, f.Context.TaskTestEvidence.Single().Results);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("syntax")]
    [InlineData("oversized")]
    [InlineData("outside")]
    [InlineData("wrong-class")]
    public async Task First_review_ignores_bad_or_nonmatching_declaration_files(string shape)
    {
        using var f = new RepairFixture();
        AddDeclarationEvidence(f, DeclarationRows());
        using var baseline = await f.Review();
        var expected = f.ReviewBlock;
        // A sibling temp directory guarantees an existing, otherwise matching traversal target.
        using var outside = new RepairFixture();
        outside.Write("SharedReplanTests.cs", DeclarationSource);
        var path = shape == "outside"
            ? Path.GetRelativePath(f.Root.FullName, Path.Combine(outside.Root.FullName, "SharedReplanTests.cs"))
            : DeclarationFixture;
        if (shape is not ("missing" or "outside")) f.Write(path, shape switch
        {
            "syntax" => DeclarationSource + " class Broken {",
            "oversized" => DeclarationSource + new string(' ', 1_000_001),
            _ => DeclarationSource.Replace("SharedTests", "OtherTests")
        });
        f.Change(path);
        using var actual = await f.Review();
        Assert.Equal(expected, f.ReviewBlock);
    }

    [Fact]
    public async Task Declared_method_hints_use_unescaped_names_and_ignore_nested_methods()
    {
        using var f = new RepairFixture();
        f.Write(DeclarationFixture, "namespace Ns; partial class @SharedTests { void @Late_fact() {} class Nested { void Late_theory() {} } }");
        f.Change(DeclarationFixture);
        AddDeclarationEvidence(f, DeclarationRows());
        using var review = await f.Review();
        var rows = review.RootElement[0].GetProperty("results");
        Assert.Equal("Ns.SharedTests.Late_fact", rows[0].GetProperty("method").GetString());
        Assert.DoesNotContain(rows.EnumerateArray(), r => r.GetProperty("method").GetString() == "Ns.SharedTests.Late_theory");
    }

    [Fact]
    public void Complete_projection_keeps_failure_priority_under_a_single_row_budget()
    {
        var pass = new SelectedTestActual("Ns.SharedTests.Pass", "Pass", SelectedTestOutcome.Passed);
        var fail = new SelectedTestActual("Ns.SharedTests.Fail", "Fail", SelectedTestOutcome.Failed);
        var evidence = new TaskTestVerificationEvidence("test", "configured", [], [pass, fail]) { FallbackReason = "unknown" };
        var budget = JsonSerializer.Serialize(fail, TaskTestVerificationEvidence.Json).Length + 1;
        Assert.Equal(fail, Assert.Single(evidence.ForReview([], budget).Results));
    }

    [Fact]
    public void Referenced_outcomes_are_not_invented_and_nonpasses_keep_priority()
    {
        SelectedTestActual[] rows = [new("App.Tests.Fixture.Present", "Present", SelectedTestOutcome.Passed),
            new("App.Tests.Fixture.Broken", "Broken", SelectedTestOutcome.Failed)];
        var evidence = new TaskTestVerificationEvidence("test", "full", [], rows) { FallbackReason = "unknown" };
        var json = TaskTestEvidenceFormatter.Format([evidence], [], ["Present MissingCase"]);
        using var document = JsonDocument.Parse(json);
        var results = document.RootElement[0].GetProperty("results");
        Assert.Equal("Failed", results[0].GetProperty("outcome").GetString());
        Assert.Equal(2, results.GetArrayLength());
        Assert.DoesNotContain("MissingCase", json);
    }

    public static IEnumerable<object[]> SourceBoundaryCases()
    {
        foreach (var target in new[] { "tests/App.Tests/App.Tests.csproj", "App.Tests.csproj" })
        foreach (var directory in new[] { "src", "lib" })
        foreach (var fixture in new[] { "ProductTests", "ConsumerTests" })
        foreach (var source in new[]
        {
            "class Product { int[] values = new int[16]; int First() => values[0]; }",
            "class Product : Base { }",
            "partial class Product(int value) { string Text() => $\"{value}\"; }"
        }) yield return [target, directory, fixture, source];
    }

    [Theory]
    [MemberData(nameof(SourceBoundaryCases))]
    public async Task Proven_production_inputs_preserve_both_routes_independent_of_body_and_directory(string target, string directory, string fixture, string source)
    {
        using var f = new RepairFixture();
        f.Write(directory + "/Product.cs", source);
        var testDirectory = target == "App.Tests.csproj" ? "" : "tests/App.Tests/";
        f.Write(testDirectory + fixture + ".cs", $"namespace App.Tests; class {fixture} {{ Product product; }}");
        f.Change(directory + "/Product.cs");
        var row = new SelectedTestActual($"App.Tests.{fixture}.Works", "Works", SelectedTestOutcome.Passed);
        var runner = new RoutedCommands(request => request.Args.Contains($"FullyQualifiedName~.{fixture}.")
            ? (0, ActualTrx(row)) : (1, ActualTrx(row with { Outcome = SelectedTestOutcome.Failed })));
        Assert.Null(await f.Check(runner, Command with { Args = ["test", target] }));
        Assert.Contains($"FullyQualifiedName~.{fixture}.", Assert.Single(runner.Calls).Args);
        Assert.Equal("selected classes", Assert.Single(f.Context.TaskTestEvidence).Scope);
        using var review = await f.Review();
        AssertRow(review.RootElement[0].GetProperty("results"), row);
    }

    [Theory]
    [InlineData("global", false)]
    [InlineData("global-after-namespace", false)]
    [InlineData("abstract", false)]
    [InlineData("file-local", false)]
    [InlineData("file-local-second", false)]
    [InlineData("file-local-second", true)]
    [InlineData("inherited", false)]
    [InlineData("inherited", true)]
    public async Task Unsupported_runtime_identities_cannot_be_authorized_by_a_passing_namesake(string shape, bool oversized)
    {
        using var f = new RepairFixture();
        var source = shape switch
        {
            "global" => "class ConsumerTests { }",
            "global-after-namespace" => "namespace Empty { } class ConsumerTests { }",
            "abstract" => "namespace App.Tests; abstract class ConsumerTests { [Theory] public void Theory(int value) { } }",
            "file-local" => "namespace App.Tests; file class ConsumerTests { }",
            "file-local-second" => "namespace App.Tests; class ConsumerTests { } file class OtherTests { }",
            _ => "namespace App.Tests; class ConsumerTests { } abstract class SharedCases { [Theory] public void Theory(int value) { } }"
        };
        f.Write("tests/App.Tests/ConsumerTests.cs", source);
        f.Change("tests/App.Tests/ConsumerTests.cs");
        var method = shape switch
        {
            "global" or "global-after-namespace" => "ConsumerTests.Works",
            "file-local" => "App.Tests.<ConsumerTests>F123__ConsumerTests.Theory",
            "file-local-second" => "App.Tests.<ConsumerTests>F123__OtherTests.Theory",
            _ => "App.SpecializedCases.Theory"
        };
        var affected = new SelectedTestActual(method, method + "(value: " + (oversized ? new string('x', 60_000) : "42") + ")", SelectedTestOutcome.Passed);
        var namesake = new SelectedTestActual(Method, Method, SelectedTestOutcome.Passed);
        var runner = new ScopeSensitiveCommands(ActualTrx(namesake, affected), ActualTrx(namesake));
        Assert.Null(await f.Check(runner));
        Assert.DoesNotContain("--filter", Assert.Single(runner.Calls).Args);
        using var durable = f.Durable();
        AssertRow(durable.RootElement.GetProperty("results"), affected);
        using var review = await f.Review();
        var entry = review.RootElement[0];
        Assert.Equal(0, entry.GetProperty("omittedResults").GetInt32());
        if (oversized)
        {
            Assert.Equal(1, entry.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
            Assert.True(entry.GetProperty("evidenceLimited").GetBoolean());
        }
        else
        {
            AssertRow(entry.GetProperty("results"), affected);
            Assert.False(entry.GetProperty("evidenceLimited").GetBoolean());
        }
    }

    [Fact]
    public async Task Conventional_filter_does_not_execute_a_failing_suffix_namesake()
    {
        using var f = new RepairFixture();
        f.Write("tests/App.Tests/ConsumerTests.cs", "namespace App.Tests; class ConsumerTests { }");
        f.Write("tests/App.Tests/OtherConsumerTests.cs", "namespace App.Tests; class OtherConsumerTests { }");
        f.Change("tests/App.Tests/ConsumerTests.cs");
        var runner = new RoutedCommands(request => request.Args.Contains("FullyQualifiedName~.ConsumerTests.")
            ? (0, Trx()) : (1, SelectedTestExecutionTests.Trx([(Method, "Passed"), ("App.Tests.OtherConsumerTests.Fails", "Failed")])));
        Assert.Null(await f.Check(runner));
        Assert.Contains("FullyQualifiedName~.ConsumerTests.", Assert.Single(runner.Calls).Args);
        Assert.Equal(Method, Assert.Single(Assert.Single(f.Context.TaskTestEvidence).Results).Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nonconventional_reasons_survive_execution_and_dispatched_review(bool mismatch)
    {
        using var f = new RepairFixture();
        f.Write("tests/App.Tests/InvoiceScenarios.cs", "namespace App.Tests; class " + (mismatch ? "OtherTests" : "InvoiceScenarios") + " { }");
        f.Change("tests/App.Tests/InvoiceScenarios.cs");
        var runner = new ScopeSensitiveCommands(Trx());
        Assert.Null(await f.Check(runner));
        Assert.DoesNotContain("--filter", Assert.Single(runner.Calls).Args);
        using var durable = f.Durable();
        using var review = await f.Review();
        foreach (var reason in new[] { durable.RootElement.GetProperty("fallbackReason").GetString()!, review.RootElement[0].GetProperty("fallbackReason").GetString()! })
        {
            Assert.Contains("filename outside *Tests convention", reason);
            Assert.Equal(mismatch, reason.Contains("Different", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Mixed_changes_preserve_priority_at_arbitrary_nesting_and_skip_oversized_predecessors()
    {
        using var f = new RepairFixture();
        f.Write("tests/App.Tests/ConsumerTests.cs", "namespace App.Tests; class ConsumerTests { }");
        f.Write("tests/App.Tests/MysteryCases.cs", "#if UNKNOWN\nclass MysteryCases {}\n#endif");
        f.Write("tests/App.Tests/FixtureCases.cs", "namespace App.Tests; partial class FixtureCases { }");
        f.Change("tests/App.Tests/ConsumerTests.cs", "tests/App.Tests/MysteryCases.cs", "tests/App.Tests/FixtureCases.cs");
        var longRow = new SelectedTestActual("App.Tests.ConsumerTests.Huge", new string('x', 60_000), SelectedTestOutcome.Passed);
        var prefix = Enumerable.Range(0, 100).Select(i => new SelectedTestActual("App.UnrelatedCases.One", new string('x', 1000) + i, SelectedTestOutcome.Passed));
        var known = new SelectedTestActual(Method, "Dependency(value: 42)", SelectedTestOutcome.Passed);
        var nested = new SelectedTestActual("Qa.Unit.Container+FixtureCases+NestedCases.Theory", "Nested(value: 42)", SelectedTestOutcome.Passed);
        var skipped = new SelectedTestActual("App.UnrelatedCases.Skipped", "Skipped", SelectedTestOutcome.Skipped);
        var rows = new[] { longRow }.Concat(prefix).Concat([known, nested, skipped]).ToArray();
        var runner = new ScopeSensitiveCommands(ActualTrx(rows));
        Assert.Null(await f.Check(runner));
        Assert.DoesNotContain("--filter", Assert.Single(runner.Calls).Args);
        using var review = await f.Review();
        var entry = review.RootElement[0];
        AssertRow(entry.GetProperty("results"), known);
        AssertRow(entry.GetProperty("results"), nested);
        AssertRow(entry.GetProperty("results"), skipped);
        Assert.Equal(rows.Length, entry.GetProperty("results").GetArrayLength() + entry.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        Assert.Equal(0, entry.GetProperty("omittedResults").GetInt32());
        Assert.True(entry.GetProperty("evidenceLimited").GetBoolean());
        using var durable = f.Durable();
        Assert.Equal(rows.Length, durable.RootElement.GetProperty("results").GetArrayLength());
    }

    [Fact]
    public async Task Selected_and_fallback_commands_share_the_complete_serialized_prompt_budget()
    {
        using var f = new RepairFixture();
        f.Write("tests/App.Tests/ConsumerTests.cs", "namespace App.Tests; class ConsumerTests { }");
        f.Change("tests/App.Tests/ConsumerTests.cs");
        var selectedRows = Enumerable.Range(0, 200).Select(i => new SelectedTestActual(Method, new string('界', 100) + i, SelectedTestOutcome.Passed)).ToArray();
        Assert.Null(await f.Check(new ScopeSensitiveCommands(ActualTrx(selectedRows), ActualTrx(selectedRows))));
        Assert.Null(f.Context.TaskTestEvidence[0].FallbackReason);
        f.Write("tests/App.Tests/UnknownCases.cs", "#if UNKNOWN\nclass UnknownCases {}\n#endif");
        f.Change("tests/App.Tests/ConsumerTests.cs", "tests/App.Tests/UnknownCases.cs");
        var fallbackRows = selectedRows.Append(new SelectedTestActual("App.Cases.Skipped", "Skipped", SelectedTestOutcome.Skipped)).ToArray();
        Assert.Null(await f.Check(new ScopeSensitiveCommands(ActualTrx(fallbackRows)), Command with { Name = "tests2" }));
        Assert.NotNull(f.Context.TaskTestEvidence[1].FallbackReason);
        using var review = await f.Review();
        Assert.Equal(2, review.RootElement.GetArrayLength());
        for (var i = 0; i < 2; i++)
        {
            var entry = review.RootElement[i];
            Assert.True(entry.GetProperty("evidenceLimited").GetBoolean());
            Assert.Equal(f.Context.TaskTestEvidence[i].Results.Count,
                entry.GetProperty("results").GetArrayLength() + entry.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
            Assert.Equal(0, entry.GetProperty("omittedResults").GetInt32());
        }
        AssertRow(review.RootElement[1].GetProperty("results"), fallbackRows[^1]);
        var events = f.Output.Lines.Where(l => l.Kind == "test-impact-evidence").Select(l => JsonDocument.Parse(l.Text)).ToArray();
        try
        {
            Assert.Equal(selectedRows.Length, events[0].RootElement.GetProperty("results").GetArrayLength());
            Assert.Equal(fallbackRows.Length, events[1].RootElement.GetProperty("results").GetArrayLength());
        }
        finally { foreach (var json in events) json.Dispose(); }
    }
}
