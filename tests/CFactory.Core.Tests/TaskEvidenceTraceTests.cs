using System.Text;
using System.Text.Json;
using CFactory.Core;
using CFactory.Core.TestImpact;

namespace CFactory.Core.Tests;

/// <summary>Trace an unchanged required theory from the planner to the actual review request.</summary>
public sealed class TaskEvidenceTraceTests
{
    private const string Project = "tests/Store/Store.csproj";
    private const string Binary = "tests/Store/bin/Store.dll";
    private const string Method = "Example.Boundary.Save";
    private const string Exact = Method + "(value: 4)";
    private const string Similar = Method + "(value: 40)";
    private const string Source = """
        namespace Xunit { public class TheoryAttribute : System.Attribute {} }
        namespace Example { public class Boundary {
            [Xunit.Theory] public void Save(int value) {}
            [Xunit.Theory] public void SaveOther(int value) {}
        } }
        """;
    private const string Plan = """
        {"summary":"Store values","gaps":[],"criteria":[{"id":"AC1","text":"Values survive reload","check":"test",
         "verification":{"risk":"loss","existingEvidence":"round trip","gaps":"boundary","level":"unit","ownership":"Store"}}],
         "tasks":[{"title":"Store","description":"Store values","criteria":["AC1"],
          "evidence":{"criterion":"AC1","condition":"Save 4","expected":"Reload 4","requiredCases":[
           {"project":"tests/Store/Store.csproj","method":"Example.Boundary.Save","caseName":"Example.Boundary.Save(value: 4)"}]}}]}
        """;

    private static AgentResult Answer(string text) => new(true, null, 1, 1, text);

    private static VerifyCommand Configure(TaskRecoveryHarness h, bool impact)
    {
        var build = new VerifyCommand { Name = "build", Command = "dotnet", Args = ["build"] };
        var test = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", Project] };
        if (!impact) test.Args.AddRange(["--filter", "FullyQualifiedName=" + Method]);
        h.Config.Repos["r"] = h.Config.Repos["r"] with
        {
            Verify = [build, test], FinalVerification = true, SelfVerify = false,
            TestImpact = impact ? new TestImpactConfig { Replaces = ["test"], TestAssemblies = [Binary] } : null
        };
        h.Workspaces.SeedFiles[Project] = Encoding.UTF8.GetBytes("<Project/>");
        h.Workspaces.SeedFiles["tests/Store/Boundary.cs"] = Encoding.UTF8.GetBytes(Source);
        using var image = FixtureCompiler.Compile("Store", Source, true).Image;
        h.Workspaces.SeedFiles[Binary] = Assert.IsType<MemoryStream>(image).ToArray();
        return test;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Earlier_pass_cannot_clear_a_changed_repair_with_only_a_similar_row(bool impact)
    {
        await using var h = new TaskRecoveryHarness();
        Configure(h, impact);
        var edits = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            if (request.Role == "investigate") return Task.FromResult(Answer(Plan));
            if (request.Role == "review")
                return Task.FromResult(Answer("""
                    {"summary":"rejected","findings":[{"severity":"must","criterion":"AC1","file":"seed.txt","line":1,
                    "problem":"Not stored","fix":"Write the value","criterionEvidence":{"kind":"defect","trigger":"Reload","failure":"Value lost"}}]}
                    """));
            File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), $"candidate {++edits}");
            if (edits == 1) return Task.FromResult(Answer("done"));
            using var checklist = JsonDocument.Parse(request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
            var id = Assert.Single(checklist.RootElement.EnumerateArray()).GetProperty("id").GetString();
            return Task.FromResult(Answer(JsonSerializer.Serialize(new
            {
                dispositions = new[] { new { id, status = "addressed", change = "Store value", reference = "seed.txt" } }
            })));
        };
        var directories = new HashSet<string>();
        h.Commands.Choose = request =>
        {
            if (request.Args[0] == "build") return FakeCommand.Pass();
            Assert.True(directories.Add(request.Args[request.Args.ToList().IndexOf("--results-directory") + 1]));
            ConfiguredTestReport.Write(request, Path.GetFullPath(Binary, request.WorkingDirectory),
                (Method, edits == 1 ? Exact : Similar, "Passed"));
            return FakeCommand.Pass();
        };
        var run = await h.FailAsync();
        Assert.Equal(["investigate", "implement", "review", "implement"], h.Runner.Requests.Select(r => r.Role));
        Assert.False(Assert.Single(await h.Store.ListReviewsAsync(run.Id)).Approved);
        Assert.Equal(2, directories.Count);
        Assert.Empty(h.Workspaces.Commits);
        Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        var last = (await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Last().Feedback;
        Assert.Equal("missing-required-result", last.Reason);
        Assert.Contains("exact-case mismatch", last.ExecutionDiagnostic);
        Assert.Contains(Similar, last.ExecutionDiagnostic);
        Assert.DoesNotContain(Exact + " — Passed", last.ExecutionDiagnostic);
        var gates = new List<TaskGateObservation>();
        foreach (var edit in (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement"))
            gates.AddRange((await h.Store.ListOutputAsync(edit.Id)).Select(e => TaskGateObservation.Read(edit, e)).OfType<TaskGateObservation>());
        var ready = Assert.Single(gates, g => g.Phase == "ready");
        var rejected = Assert.Single(gates, g => g.Reason == last.Reason);
        Assert.NotEqual(ready.Candidate, rejected.Candidate);
        Assert.Equal(Similar, Assert.Single(rejected.Cases).Name);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Green_command_without_trustworthy_TRX_stops_at_capture(bool impact, bool malformed)
    {
        await using var h = new TaskRecoveryHarness(maxVerifyRepairs: 3);
        Configure(h, impact);
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "investigate") return Task.FromResult(Answer(Plan));
            File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, "seed.txt"), "implementation");
            return Task.FromResult(Answer("Everything passed"));
        };
        h.Commands.Choose = request =>
        {
            if (request.Args[0] == "test" && malformed)
            {
                var dir = request.Args[request.Args.ToList().IndexOf("--results-directory") + 1];
                File.WriteAllText(Path.Combine(dir, "bad.trx"), "<TestRun></private-runner-sentinel>");
            }
            return FakeCommand.Pass();
        };
        var run = await h.FailAsync();
        Assert.Equal(["investigate", "implement"], h.Runner.Requests.Select(r => r.Role));
        Assert.Empty(h.Workspaces.Commits);
        var failure = Assert.Single(await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Feedback;
        Assert.Equal("untrusted-test-results", failure.Reason);
        Assert.Equal(VerificationRoute.Factory, failure.Routing?.Kind);
        Assert.Contains(Exact, failure.ExecutionDiagnostic);
        Assert.Contains("Operator:", failure.ExecutionDiagnostic);
        Assert.DoesNotContain("private-runner-sentinel", failure.ExecutionDiagnostic);
        Assert.Contains(malformed ? "invalid or unreadable TRX" : "no TRX", failure.ExecutionDiagnostic);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Required_pass_from_unchanged_fixture_reaches_the_reviewer_and_history(bool impact)
    {
        await using var h = new TaskRecoveryHarness();
        var test = Configure(h, impact);
        // Same fixture, method and runtime display names, but a different producer.
        const string other = "tests/Archive/bin/Archive.dll";
        h.Workspaces.SeedFiles["tests/Archive/Archive.csproj"] = Encoding.UTF8.GetBytes("<Project/>");
        using var duplicate = FixtureCompiler.Compile("Archive", Source, true).Image;
        h.Workspaces.SeedFiles[other] = Assert.IsType<MemoryStream>(duplicate).ToArray();
        if (impact) h.Config.Repos["r"].TestImpact!.TestAssemblies.Add(other);
        var order = new List<string>();
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            var panel = request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);
            order.Add(panel ? "panel" : request.Role);
            if (request.Role == "investigate") return Task.FromResult(Answer(Plan));
            if (request.Role == "implement")
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), "implementation only");
                return Task.FromResult(Answer("Implementation complete"));
            }
            return Task.FromResult(Answer(panel
                ? """{"summary":"reviewed","criteria":[{"id":"AC1","met":true,"reason":"inspected"}],"findings":[]}"""
                : """{"summary":"reviewed","findings":[]}"""));
        };
        h.Commands.Choose = request =>
        {
            var final = h.Workspaces.Commits.Count != 0;
            order.Add((final ? "final:" : "") + request.Args[0]);
            if (request.Args[0] == "build") return FakeCommand.Pass();
            var dll = Path.GetFullPath(Binary, request.WorkingDirectory);
            if (impact && !final)
            {
                Assert.Equal(dll, request.Args[1]);
                var settings = File.ReadAllText(request.Args[request.Args.ToList().IndexOf("--settings") + 1]);
                Assert.Contains("FullyQualifiedName=" + Method, settings);
                Assert.DoesNotContain("SaveOther", settings);
            }
            else Assert.Equal(test.Args, request.Args.Take(test.Args.Count));
            if (request.Args.Contains("--results-directory"))
                ConfiguredTestReport.Write(request, dll, (Method, Similar, "Passed"), (Method, Exact, "Passed"));
            return FakeCommand.Pass();
        };
        var run = await h.FailAsync(RunState.Succeeded);
        await h.ReopenAsync();
        Assert.Equal(["investigate", "implement", "build", "test", "review", "final:build", "final:test", "panel"], order);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal(new SelectedTest(Project, Method, Exact), Assert.Single(task.Evidence!.RequiredCases!));
        Assert.Equal(["seed.txt"], Assert.Single(h.Workspaces.Commits).Paths);
        Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var edit = Assert.Single(executions, e => e.Stage == "implement");
        var events = await h.Store.ListOutputAsync(edit.Id);
        if (impact)
        {
            using var selection = JsonDocument.Parse(Assert.Single(events, e => e.Kind == "test-impact-selection").Text);
            Assert.Equal(Method, Assert.Single(selection.RootElement.GetProperty("direct").EnumerateArray()).GetString());
        }
        using var captured = JsonDocument.Parse(Assert.Single(events, e => e.Kind == (impact ? "test-impact-evidence" : "task-test-evidence")).Text);
        var recorded = captured.RootElement.GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal([Similar, Exact], recorded.Select(r => r.GetProperty("testName").GetString()));
        Assert.All(recorded, row =>
        {
            Assert.Equal(Project, row.GetProperty("project").GetString());
            Assert.Equal(Method, row.GetProperty("method").GetString());
            Assert.Equal("Passed", row.GetProperty("outcome").GetString());
        });
        var ready = Assert.Single(events.Select(e => TaskGateObservation.Read(edit, e)), e => e?.Phase == "ready")!;
        Assert.NotEmpty(ready.Candidate!);
        using var readiness = JsonDocument.Parse(Assert.Single(events, e => e.Kind == "task-readiness").Text);
        Assert.Equal(ready.Candidate, readiness.RootElement.GetProperty("candidate").GetString());
        Assert.Equal(2, readiness.RootElement.GetProperty("observedCases").GetInt32());
        Assert.Contains(ready.Cases, row => row.Project == Project && row.Name == Exact && row.Outcome == "Passed");
        var review = h.Runner.Requests[2];
        using var lookup = JsonDocument.Parse(await review.ReadTestResults!(Exact, 0, default));
        var found = Assert.Single(lookup.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal(Project, found.GetProperty("project").GetString());
        Assert.Equal(Exact, found.GetProperty("testName").GetString());
        Assert.Equal("Passed", found.GetProperty("outcome").GetString());
        // A planned name elsewhere in the prompt is not a recorded outcome.
        using var appendix = JsonDocument.Parse(review.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0]);
        var rows = appendix.RootElement.EnumerateArray().SelectMany(e => e.GetProperty("results").EnumerateArray());
        Assert.Contains(rows, r => r.GetProperty("project").GetString() == Project && r.GetProperty("method").GetString() == Method &&
            r.GetProperty("testName").GetString() == Exact && r.GetProperty("outcome").GetString() == "Passed");
    }
}
