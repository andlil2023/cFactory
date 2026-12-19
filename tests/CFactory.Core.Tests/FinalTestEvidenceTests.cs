using System.Text.Json;
using CFactory.Storage;

namespace CFactory.Core.Tests;

public sealed class FinalTestEvidenceTests : IDisposable
{
    private const string Project = "tests/Proof.csproj";
    private const string Method = "Proof.Dispatch.Retry";
    private const string Row = Method + "(n: 1)";
    private const string Binary = "tests/bin/Proof.dll";
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("cf-final-proof-");
    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("passed")]
    [InlineData("missing-report")]
    [InlineData("missing-fixture-member")]
    [InlineData("different-row")]
    [InlineData("duplicate")]
    [InlineData("skipped")]
    [InlineData("failed")]
    [InlineData("unknown-producer")]
    [InlineData("rebuilt")]
    public async Task Configured_final_pass_requires_fresh_proof_and_only_publishes_it_for_the_verified_candidate(string scenario)
    {
        var database = Path.Combine(root.FullName, "test.db");
        var tree = Path.Combine(root.FullName, "tree");
        var provider = new RecoveryWorkspaceProvider();
        provider.SeedFiles[Project] = "<Project />"u8.ToArray();
        const string fixture = "tests/Dispatch.cs";
        if (scenario is "passed" or "missing-fixture-member")
        {
            var extra = scenario == "missing-fixture-member" ? "[Xunit.Fact] public void AlsoRequired() {}" : "";
            var source = $$"""namespace Proof { public class Dispatch { [Xunit.Fact] public void Retry() {} {{extra}} } }""";
            provider.SeedFiles[fixture] = System.Text.Encoding.UTF8.GetBytes(source);
            TaskGoalGateTests.CompileFixture(tree, Binary, "Proof", source + "namespace Xunit { public class FactAttribute : System.Attribute {} }");
        }
        else provider.SeedFiles[Binary] = [1, 2, 3];
        var workspace = await provider.CreateAsync(root.FullName, "main", tree, "test", default);
        var commands = new FakeCommandRunner();
        var dll = Path.Combine(tree, Binary);
        commands.OnRun = request =>
        {
            if (request.FileName != "dotnet")
            {
                if (scenario == "rebuilt") File.WriteAllBytes(dll, [9]);
                return;
            }
            Assert.Contains("--results-directory", request.Args);
            if (scenario == "missing-report") return;
            var name = scenario == "different-row" ? Method + "(n: 2)" : Row;
            var result = scenario switch { "failed" => "Failed", "skipped" => "NotExecuted", _ => "Passed" };
            TaskGoalGateTests.WriteReport(request, scenario == "unknown-producer" ? Path.Combine(tree, "Other.dll") : dll,
                (Method, name, result), (Method, scenario == "duplicate" ? Row : Method + "(n: 3)", "Passed"));
        };
        Run run;
        await using (var store = new SqliteRunStore(database, TimeProvider.System))
        {
            await store.InitializeAsync();
            run = await store.AddEnrolledRunAsync("text", "proof", PbiSnapshot.Create("proof"), "repo", tree,
                [new() { Name = "test", Command = "dotnet", Args = ["test", Project] }, new() { Name = "check", Command = "check" }], agentBackend: AgentBackends.Pi);
            await store.AddTasksAsync(run.Id, 1, [new("Delivery", "", ["AC1"], [], Evidence: new("AC1", "dispatch", "retry")
                { RequiredCases = [new(Project, Method, Row)], FixtureFiles = provider.SeedFiles.ContainsKey(fixture) ? [fixture] : null })]);
            await store.SetTaskDoneAsync(run.Id, 1, provider.Head, ["code.cs"]);
            run = await store.SetRunCommitAsync(run.Id, provider.Head, ["code.cs"]);
            var previous = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, 1);
            await store.AppendOutputAsync(previous.Id, "task-test-evidence", JsonSerializer.Serialize(
                new TaskTestVerificationEvidence("test", "configured test command", [], [new(Method, Row, SelectedTestOutcome.Passed)]), TaskTestVerificationEvidence.Json));
            await store.FinishExecutionAsync(previous.Id, ExecutionState.Succeeded, 1, 1, null);
            var context = new RunContext(run, tree) { Workspace = workspace };
            var end = await FinalVerificationGate.ExecuteAsync(store, provider, commands, context, false, true, true, _ => Task.CompletedTask, default);
            var invocation = Assert.Single(await store.ListFinalVerificationsAsync(run.Id));
            if (scenario != "passed")
            {
                Assert.NotNull(end);
                Assert.Null(end.FailedCommand);
                Assert.False(invocation.Completed);
                Assert.Null(await store.FindFinalVerificationPassAsync(run.Id, provider.Head));
                Assert.DoesNotContain(await store.ListOutputAsync(invocation.ExecutionId), o => o.Kind == FinalTestEvidence.Kind);
                return;
            }
            Assert.Null(end);
            Assert.True(invocation.Completed);
        }
        await using var reopened = new SqliteRunStore(database, TimeProvider.System);
        await reopened.InitializeAsync();
        var pass = Assert.IsType<FinalVerificationInvocation>(await reopened.FindFinalVerificationPassAsync(run.Id, provider.Head));
        foreach (var stale in new FinalVerificationInvocation?[] { null, pass with { CandidateSha = "other" },
                     pass with { Completed = false }, pass with { Id = pass.Id + 1 }, pass with { RunId = run.Id + 1 } })
        {
            var historical = await RecordedTaskResultLookup.BindAsync(reopened, run.Id, default, stale);
            using var old = JsonDocument.Parse(await historical(Row, 0, default));
            Assert.Contains("historical", old.RootElement.GetProperty("source").GetString());
            Assert.Equal(1, old.RootElement.GetProperty("totalMatches").GetInt32());
        }
        var runner = new FakeAgentRunner();
        runner.Handler = (call, _, _) => Task.FromResult(new AgentResult(true, null, 1, 1,
            """{"summary":"pass","criteria":[{"id":"AC1","met":true}],"findings":[]}"""));
        var config = new FactoryConfig { AgentBackend = AgentBackends.Pi, Pi = new() { DefaultModel = "model" }, Reviewers = [new() { Name = "acceptance" }] };
        var runnerSteps = new StepRunner(reopened, runner, provider, config, _ => Task.CompletedTask);
        var reviewContext = new RunContext(run, tree) { Workspace = workspace,
            Specification = new(1, SpecificationOutcome.Clear, "test", [new("AC1", "retry", null, CriterionCheck.Test, null)], [], []) };
        Assert.Null(await runnerSteps.RunAsync(new ReviewPanelStep(reopened, provider, config, new RepoConfig { Review = true }, ""), reviewContext, default));
        var lookup = Assert.Single(runner.Requests).ReadTestResults!;
        var text = await lookup(Row, 0, default);
        Assert.DoesNotContain(root.Name, text);
        using var page = JsonDocument.Parse(text);
        Assert.Contains($"final verification on candidate {provider.Head}, invocation {pass.Id}", page.RootElement.GetProperty("source").GetString());
        var row = Assert.Single(page.RootElement.GetProperty("results").EnumerateArray());
        Assert.Equal("Passed", row.GetProperty("outcome").GetString());
        Assert.Equal(Project, row.GetProperty("project").GetString());
        Assert.Equal(TaskExecutionProof.ImageHash(dll), row.GetProperty("image").GetString());
        Assert.Equal(0, row.GetProperty("position").GetInt32());
    }
}
