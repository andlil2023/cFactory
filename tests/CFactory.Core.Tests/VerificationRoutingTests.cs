using System.Text;

namespace CFactory.Core.Tests;

public sealed class VerificationRoutingTests
{
    private const string Project = "tests/Proof.csproj";
    private const string Binary = "tests/bin/Proof.dll";
    private const string Method = "Proof.Dispatch.Retry";
    private const string Sibling = "Proof.Dispatch.Repair";
    private const string Workflow = "Proof.Workflow.Verify";
    private const string Fixture = "tests/Dispatch.cs";
    private const string Plan = """
        {"summary":"verification","criteria":[{"id":"AC1","text":"retry","check":"test",
        "verification":{"risk":"retry","existingEvidence":"unknown","gaps":"missing","level":"unit","ownership":"Deliver"}}],"gaps":[],
        "tasks":[{"title":"Deliver","description":"support retry","criteria":["AC1"],
        "evidence":{"criterion":"AC1","condition":"dispatch","expected":"retry succeeds",
        "requiredCases":[{"project":"tests/Proof.csproj","method":"Proof.Dispatch.Retry"}]}}]}
        """;
    private const string Source = """
        namespace Xunit { public class FactAttribute : System.Attribute {} }
        namespace Proof { public class Dispatch {
            [Xunit.Fact] public void Repair() {}
            [Xunit.Fact] public void Retry() {}
        } }
        """;

    [Theory]
    [InlineData("contradiction", 3, 1)]
    [InlineData("missing-report", 3, 1)]
    [InlineData("invalid-report", 3, 1)]
    [InlineData("filter", 3, 1)]
    [InlineData("empty-filter", 3, 1)]
    [InlineData("gap", 3, 2)]
    [InlineData("gap", 0, 2)]
    [InlineData("pause", 3, 2)]
    [InlineData("pause", 0, 2)]
    [InlineData("progress", 3, 3)]
    [InlineData("missing-method", 3, 2)]
    [InlineData("assertion", 3, 2)]
    [InlineData("compiler", 3, 2)]
    public async Task Scheduler_routes_evidence_before_spending_another_edit(string scenario, int repairs, int expectedEdits)
    {
        await using var h = new TaskRecoveryHarness(maxVerifyRepairs: repairs, maxReplans: 2);
        var configured = new VerifyCommand { Name = "test", Command = "dotnet", Args = ["test", Project] };
        var filtered = scenario is "filter" or "empty-filter";
        if (filtered) configured.Args.AddRange(["--filter", "FullyQualifiedName=" + Workflow]);
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Verify = [configured] };
        h.Workspaces.SeedFiles[Project] = Encoding.UTF8.GetBytes("<Project/>");
        var edits = 0;
        var checks = 0;
        var reviews = 0;
        var fixedCollector = false;
        h.ReadTaskProof = (evidence, rows, root) =>
        {
            var missing = TaskExecutionProof.Missing(evidence, rows, root);
            if (scenario != "contradiction" || fixedCollector) return missing;
            Assert.Null(missing);
            return new(Method, Method, Project);
        };
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string answer;
            if (request.Role == "investigate") answer = filtered ? Plan.Replace(
                "\"requiredCases\":[{\"project\":\"tests/Proof.csproj\",\"method\":\"Proof.Dispatch.Retry\"}]", "\"fixtureFiles\":[\"tests/Dispatch.cs\"]") : Plan;
            else if (request.Role == "implement")
            {
                edits++;
                if (scenario == "pause" && edits == 2)
                    return Task.FromResult(new AgentResult(false, "limit", 0, 0, UsageLimited: true, LimitResetsAt: DateTimeOffset.UtcNow.AddHours(1)));
                if (edits == 1 || scenario == "missing-method")
                {
                    var code = scenario == "missing-method" && edits == 1 ? Source.Replace("public void Retry", "public void Typo") : Source;
                    TaskGoalGateTests.CompileFixture(request.WorkingDirectory, Binary, "Proof", code +
                        "namespace Proof { public class Workflow { [Xunit.Fact] public void Verify() {} } }");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, Fixture), code);
                }
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "partial.txt"), "preserve this work");
                answer = "done";
            }
            else if (request.Role == "review" && request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                answer = """{"summary":"final","criteria":[{"id":"AC1","met":true,"reason":"verified"}],"findings":[]}""";
            else
            {
                Assert.Equal("review", request.Role);
                reviews++;
                answer = """{"summary":"inspected","findings":[]}""";
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        h.Commands.Choose = request =>
        {
            checks++;
            var dll = Path.Combine(request.WorkingDirectory, Binary);
            if (scenario == "missing-report") return FakeCommand.Pass();
            if (scenario == "invalid-report")
                File.WriteAllText(Path.Combine(request.Args[request.Args.ToList().IndexOf("--results-directory") + 1], "broken.trx"), "not xml");
            else if (scenario == "assertion" && checks == 1) return FakeCommand.Fail(1, "  Failed Proof.Dispatch.Retry [1 ms]");
            else if (scenario == "compiler" && checks == 1) return FakeCommand.Fail(1, "Dispatch.cs(8,1): error CS1002: ; expected");
            else if (scenario == "progress" && checks == 2) TaskGoalGateTests.WriteReport(request, dll, (Method, Method, "NotExecuted"));
            else if (scenario == "empty-filter") TaskGoalGateTests.WriteReport(request, dll);
            else if (filtered) TaskGoalGateTests.WriteReport(request, dll, (Workflow, Workflow, "Passed"));
            else if (scenario is "gap" or "pause" || (checks == 1 && scenario is "missing-method" or "progress"))
                TaskGoalGateTests.WriteReport(request, dll, (Sibling, Sibling, "Passed"));
            else TaskGoalGateTests.WriteReport(request, dll, (Method, Method, "Passed"));
            return FakeCommand.Pass();
        };
        var repaired = scenario is "missing-method" or "assertion" or "compiler" or "progress";
        var run = await h.FailAsync(repaired ? RunState.Succeeded : scenario == "pause" ? RunState.Paused : RunState.Failed);
        if (scenario == "pause")
        {
            await h.ReopenAsync();
            h.Start();
            await h.Scheduler.ResumeAsync(run.Id);
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            run = (await h.Store.GetRunAsync(run.Id))!;
        }
        Assert.Equal(expectedEdits, edits);
        Assert.Equal(expectedEdits, checks);
        Assert.Equal(repaired ? 1 : 0, reviews);
        Assert.Equal("preserve this work", File.ReadAllText(Path.Combine(run.WorktreePath!, "partial.txt")));
        var feedback = (await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Select(f => f.Feedback).ToArray();
        if (repaired)
        {
            Assert.Single(h.Workspaces.Commits);
            if (scenario != "progress") Assert.Equal(VerificationRoute.Candidate, Assert.Single(feedback).Routing?.Kind);
            return;
        }
        Assert.Empty(h.Workspaces.Commits);
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        var last = feedback.Last();
        Assert.NotNull(last.Routing);
        Assert.True(last.Routing.Stop);
        Assert.Equal(expectedEdits == 1 ? VerificationRoute.Factory : VerificationRoute.Unresolved, last.Routing.Kind);
        Assert.Contains(filtered ? Fixture : Method, run.FailureReason);
        Assert.Contains("resum", run.FailureReason);
        if (expectedEdits == 2) Assert.Equal(feedback[0].Routing!.Fingerprint, last.Routing.Fingerprint);
        await h.ReopenAsync();
        var recovery = await h.RequestAsync(run);
        var saved = await h.Store.GetTaskCheckpointAsync(run.Id, recovery.Source.Plan, 1, recovery.Source.ExecutionId);
        Assert.Equal(VerificationRoute.Checkpoint, saved?.FailureKind);
        Assert.Equal(last.Routing, (await h.Store.ListFeedbackAsync(run.Id, "implement", 1)).Last().Feedback.Routing);
        if (scenario == "gap" && repairs > 0)
        {
            await h.Scheduler.RetryAsync(run.Id, "inspect reports again", recovery);
            h.Start();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            Assert.Equal((2, 3, 0), (edits, checks, reviews));
            Assert.Empty(h.Workspaces.Commits);
            return;
        }
        if (scenario != "contradiction") return;
        fixedCollector = true;
        await h.Scheduler.RetryAsync(run.Id, "collector corrected", recovery);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal((1, 2, 1), (edits, checks, reviews));
        Assert.Single(h.Workspaces.Commits);
    }
}
