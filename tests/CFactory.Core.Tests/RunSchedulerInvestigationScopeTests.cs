using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    private static string ActivityPlan(string scenario)
    {
        string[] outcomes = ["Tool completion", "Provider state", "Execution isolation", "Heartbeat", "Bounded output", "Private metadata"];
        if (scenario == "overflow") outcomes = [.. outcomes, "Cancel stalled requests"];
        var criteria = outcomes.Select((text, i) => new { id = $"AC{i + 1}", text, check = "test", how = "Check live output",
            verification = new { risk = "leakage", existingEvidence = "unknown", gaps = "need dispatch test", level = "integration",
                ownership = i < 2 ? "Produce" : "Consume" } }).ToArray();
        var tasks = new object[]
        {
            new { title = "Produce", description = "Keep session isolation. Require SafeEmission in the selected test check.",
                criteria = new[] { "AC1", "AC2" }, evidence = new { criterion = "AC1", condition = "Tool finishes", expected = "SafeEmission passes",
                    fixtureFiles = new[] { "tests/Worker.cs" } } },
            new { title = "Consume", description = "Document timing. Preserve legacy compatibility; verify no storage writes.",
                criteria = criteria.Skip(2).Where(c => scenario != "missing" || c.id != "AC6").Select(c => c.id).ToArray() }
        };
        var gaps = scenario == "gate" ? new[] { new { severity = "blocking", problem = "SafeEmission unavailable: provide the selected test gate" } } : [];
        return JsonSerializer.Serialize(new { summary = "Report activity", criteria, tasks, gaps });
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("overflow")]
    [InlineData("gate")]
    public async Task Constraints_keep_owners_without_relaxing_the_investigation_cap(string scenario)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAcceptanceCriteria: 6);
        var verdict = JsonSerializer.Serialize(new { approved = true, summary = "ok", findings = Array.Empty<object>(),
            criteria = Enumerable.Range(1, 6).Select(i => new { id = $"AC{i}", met = true, reason = "ok" }) });
        h.Commands.OnRun = request =>
        {
            if (!request.Args.Contains("--results-directory")) return;
            const string fixture = """
                namespace Xunit { public class FactAttribute : System.Attribute {} }
                public class Worker { [Xunit.Fact] public void SafeEmission() {} }
                """;
            var tests = Path.Combine(request.WorkingDirectory, "tests");
            Directory.CreateDirectory(tests);
            File.WriteAllText(Path.Combine(tests, "Worker.cs"), fixture);
            File.WriteAllText(Path.Combine(tests, "Worker.csproj"), "<Project/>");
            TaskGoalGateTests.CompileFixture(request.WorkingDirectory, "tests/bin/Worker.dll", "Worker", fixture);
            TaskGoalGateTests.WriteReport(request, Path.Combine(tests, "bin", "Worker.dll"), ("Worker.SafeEmission", "Worker.SafeEmission", "Passed"));
        };
        Answer(h, Ok with { FinalText = ActivityPlan(scenario) }, (call, _, _) => Task.FromResult(call.Request.Role != "review"
            ? Ok : IsFinalReview(call.Request) ? FinalApprove with { FinalText = verdict } : Approve));
        var run = await h.Scheduler.SubmitAsync("pbi:42", "Worker", "Report activity, preserve isolation, run SafeEmission, document timing.", "r", h.RepoPath);
        await h.Notifier.WaitForRunStateAsync(run.Id, scenario == "complete" ? RunState.Succeeded : RunState.NeedsClarification);
        var prompt = RequestsOf(h, "investigate").First().Prompt;
        Assert.Contains("Before declaring overflow, map each obligation", prompt);
        Assert.Contains("privacy and isolation from the first producer", prompt);
        Assert.Contains("documentation and compatibility checks explicit owners", prompt);
        Assert.Contains("smallest decision needed", prompt);
        Assert.Contains("later full suite is not a substitute", prompt);
        Assert.Contains("at most 6 acceptance criteria", prompt);
        var spec = (await h.Store.GetSpecificationAsync(run.Id))!;
        if (scenario != "complete")
        {
            Assert.Empty(RequestsOf(h, "implement"));
            Assert.Contains(spec.Gaps, gap => gap.Severity == GapSeverity.Blocking && gap.Problem.Contains(scenario == "gate" ? "SafeEmission" : "AC7"));
            return;
        }
        Assert.Equal(6, spec.Criteria.Count);
        Assert.Equal(["tests/Worker.cs"], (await h.Store.ListTasksAsync(run.Id))[0].Evidence!.FixtureFiles);
        foreach (var role in new[] { "implement", "review" })
        {
            var requests = RequestsOf(h, role);
            Assert.Contains("Keep session isolation", requests[0].Prompt);
            Assert.Contains("SafeEmission", requests[0].Prompt);
            Assert.Contains("Document timing. Preserve legacy compatibility", requests[1].Prompt);
        }
        Assert.Null(InvestigationResult.Parse(ActivityPlan("missing"), true, 8, "Worker", out var rejection));
        Assert.Contains("AC6", rejection);
    }
}
