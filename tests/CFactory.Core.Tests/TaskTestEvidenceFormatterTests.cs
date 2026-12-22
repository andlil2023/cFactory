using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Review projection and formatting of recorded task test evidence.</summary>
public sealed class TaskTestEvidenceFormatterTests
{
    private const string Method = "App.Tests.ConsumerTests.Dependency";
    private static readonly string Root = Directory.CreateTempSubdirectory().FullName;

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

    private sealed class RepairFixture : IDisposable
    {
        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("cf-repair-");
        public RunContext Context { get; }
        public FakeWorkspaceProvider Workspace { get; } = new();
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
        public void Dispose() => Root.Delete(true);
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
    public void Required_cases_keep_exact_scope_and_precede_optional_passes_across_commands()
    {
        const string project = "A/Tests.csproj";
        var exact = new SelectedTestActual(Method, "Dependency(4)", SelectedTestOutcome.Passed) { Project = project };
        var sibling = exact with { TestName = "Dependency(40)" };
        var other = exact with { Project = "B/Tests.csproj" };
        var skipped = exact with { TestName = "Dependency(5)", Outcome = SelectedTestOutcome.Skipped };
        var optional = Enumerable.Range(0, 1000).Select(i =>
            new SelectedTestActual("Ns.Fixture.Other", "Other(" + i + ")", SelectedTestOutcome.Passed)).ToArray();
        TaskTestVerificationEvidence[] commands =
        [
            new("early", "configured", [], optional),
            new("late", "selected", [], [other, sibling, exact, skipped])
        ];
        var json = TaskTestEvidenceFormatter.Format(commands, [], ["Other"],
            requiredCases: [new(project, Method, exact.TestName), new(project, Method, "NeverObserved")]);
        Assert.True(json.Length <= TaskTestEvidenceFormatter.MaxCharacters);
        using var document = JsonDocument.Parse(json);
        Assert.True(document.RootElement[0].GetProperty("omittedPotentiallyRelevantResults").GetInt32() > 0);
        var late = document.RootElement[1];
        Assert.Equal(2, late.GetProperty("omittedResults").GetInt32());
        Assert.Equal(0, late.GetProperty("omittedPotentiallyRelevantResults").GetInt32());
        var shown = late.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal([skipped.TestName, exact.TestName], shown.Select(r => r.GetProperty("testName").GetString()));
        Assert.All(shown, row => Assert.Equal(project, row.GetProperty("project").GetString()));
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
}
