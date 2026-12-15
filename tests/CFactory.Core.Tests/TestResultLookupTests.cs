using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class TestResultLookupTests
{
    private static readonly SelectedTestActual Pass = new("App.Tests.PartialTests.Case", "Case(row: true)", SelectedTestOutcome.Passed);
    private static TaskTestVerificationEvidence Evidence(params SelectedTestActual[] rows) =>
        new("test", "affected projects", [], rows) { FallbackReason = "partial fixture" };

    [Fact]
    public async Task Lookup_is_immutable_current_pass_only_and_preserves_every_outcome()
    {
        var rows = new List<SelectedTestActual> { Pass, Pass with { TestName = "Case(row: false)", Outcome = SelectedTestOutcome.Failed },
            Pass with { TestName = "Case(row: skipped)", Outcome = SelectedTestOutcome.Skipped } };
        var evidence = new List<TaskTestVerificationEvidence> { Evidence() with { Results = rows } };
        var lookup = TestResultLookup.Bind(evidence);
        rows.Clear(); evidence.Clear();
        using var result = JsonDocument.Parse(await lookup(Pass.Method, 0, default));
        Assert.Equal("observed", result.RootElement.GetProperty("status").GetString());
        Assert.Equal(new[] { "Passed", "Failed", "Skipped" }, result.RootElement.GetProperty("results").EnumerateArray()
            .Select(r => r.GetProperty("outcome").GetString()));
        using var exact = JsonDocument.Parse(await lookup(Pass.TestName, 0, default));
        Assert.Single(exact.RootElement.GetProperty("results").EnumerateArray());
        using var missing = JsonDocument.Parse(await lookup("Other.Run.PreviousCase", 0, default));
        Assert.Equal("not-observed", missing.RootElement.GetProperty("status").GetString());
        using var empty = JsonDocument.Parse(await TestResultLookup.Bind([])(Pass.Method, 0, default));
        Assert.Equal("unavailable", empty.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Pages_are_bounded_complete_and_do_not_hide_oversized_or_missing_rows()
    {
        var rows = Enumerable.Range(0, 121).Select(i => Pass with { TestName = $"Case({i})" }).ToArray();
        var lookup = TestResultLookup.Bind([Evidence(rows)]);
        var count = 0;
        int? offset = 0;
        while (offset is { } page)
        {
            var json = await lookup(Pass.Method, page, default);
            Assert.True(json.Length <= TestResultLookup.MaxCharacters);
            using var result = JsonDocument.Parse(json);
            count += result.RootElement.GetProperty("results").GetArrayLength();
            var next = result.RootElement.GetProperty("nextOffset");
            offset = next.ValueKind == JsonValueKind.Null ? null : next.GetInt32();
        }
        Assert.Equal(rows.Length, count);
        var big = Evidence(Pass with { TestName = new string('\u0001', 50_000) }, Pass);
        var text = await TestResultLookup.Bind([big])(Pass.Method, 0, default);
        Assert.True(text.Length <= TestResultLookup.MaxCharacters);
        using var large = JsonDocument.Parse(text);
        Assert.Equal(1, large.RootElement.GetProperty("oversizedRows").GetInt32());
        Assert.Single(large.RootElement.GetProperty("results").EnumerateArray());
        using var partial = JsonDocument.Parse(await TestResultLookup.Bind([Evidence(Pass) with { EvidenceLimited = true }])(Pass.Method, 0, default));
        Assert.False(partial.RootElement.GetProperty("sourceComplete").GetBoolean());
        Assert.Contains("invalid-query", await lookup("", -1, default));
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => lookup(Pass.Method, 0, cts.Token));
    }

    private sealed class PopulateEvidence(TaskTestVerificationEvidence evidence) : IAttemptCheck
    {
        public int Calls { get; private set; }
        public Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct)
        { Calls++; context.TaskTestEvidence.Add(evidence); return Task.FromResult<AttemptFeedback?>(null); }
    }

    [Fact]
    public async Task Review_prompt_explains_selected_test_evidence_and_the_zero_row_case_without_fallback_wording()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "task", PbiSnapshot.Create("task"), "r", Path.GetTempPath());
        var workspace = new FakeWorkspaceProvider();
        var context = new RunContext(run, Path.GetTempPath())
        { Workspace = new(Path.GetTempPath(), Path.GetTempPath(), "branch", Path.GetTempPath(), "gitdir: fake"), TaskNumber = 1 };
        var runner = new FakeAgentRunner();
        string? prompt = null;
        runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") return Task.FromResult(new AgentResult(true, null, 0, 0, "Implemented."));
            prompt = call.Request.Prompt;
            return Task.FromResult(new AgentResult(true, null, 0, 0, "{\"summary\":\"ok\",\"findings\":[]}"));
        };
        var seed = new PopulateEvidence(new("test", "selected tests", [], []));
        var steps = new StepRunner(store, runner, workspace, new FactoryConfig(), _ => Task.CompletedTask);
        var implement = new ImplementStep([new NoChangesCheck(workspace, store), seed, new ReviewCheck(store, workspace, [])]);

        Assert.Null(await steps.RunAsync(implement, context, default));

        Assert.Contains("The evidence lists exactly which selected tests ran and their outcomes", prompt);
        Assert.Contains("Trimmed tiers and skipped tests are reported counts, not failures.", prompt);
        Assert.Contains("When the evidence has no rows, no tests reach this change and it is left to the final full run", prompt);
        Assert.Contains("must not by itself be a blocker", prompt);
        Assert.Contains("You may still require a test for new behaviour, through the normal test-quality rules.", prompt);
        Assert.DoesNotContain("full configured scope fallback", prompt);
        Assert.DoesNotContain("unsafe fixture", prompt);
        Assert.DoesNotContain("fallback summaries", prompt);
    }

    [Fact]
    public async Task First_review_can_resolve_an_omitted_pass_without_another_implementation_or_cosmetic_edit()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "task", PbiSnapshot.Create("task"), "r", Path.GetTempPath());
        var workspace = new FakeWorkspaceProvider();
        var context = new RunContext(run, Path.GetTempPath())
        { Workspace = new(Path.GetTempPath(), Path.GetTempPath(), "branch", Path.GetTempPath(), "gitdir: fake"), TaskNumber = 1 };
        context.Specification = new Specification(5, SpecificationOutcome.Clear, "s", [new Criterion("AC1", "Required behavior", null, CriterionCheck.Test, null)], [], []);
        var noise = Enumerable.Range(0, 3000).Select(i => Pass with { Method = "App.Tests.PartialTests.Noise", TestName = $"Noise({i})" });
        var seed = new PopulateEvidence(Evidence(noise.Append(Pass).ToArray()) with { ReviewFixtures = ["PartialTests"] });
        var runner = new FakeAgentRunner();
        var implements = 0;
        runner.Handler = async (call, _, ct) =>
        {
            if (call.Request.Role == "implement") { implements++; Assert.Null(call.Request.ReadTestResults); return new(true, null, 0, 0, "Implemented."); }
            if (call.Request.Prompt.Contains("<correction_data>"))
                return new(true, null, 0, 0, """{"corrections":[{"id":"F1","status":"downgraded","justification":"The lookup confirms a pass; omission alone is not a test gap."}]}""");
            var appendix = call.Request.Prompt.Split("<test_impact_evidence>")[1].Split("</test_impact_evidence>")[0];
            Assert.DoesNotContain(Pass.TestName, appendix);
            Assert.Contains("factory_test_results", call.Request.Prompt);
            Assert.Contains("inspect the test assertions and production code", call.Request.Prompt);
            Assert.Contains("execution evidence, not proof of AC coverage", call.Request.Prompt);
            Assert.Contains("exact fully qualified runtime method", call.Request.Prompt);
            Assert.Contains("nextOffset", call.Request.Prompt);
            Assert.Contains("not-observed or unavailable is unknown", call.Request.Prompt);
            var read = Assert.IsType<Func<string, int, CancellationToken, Task<string>>>(call.Request.ReadTestResults);
            using var result = JsonDocument.Parse(await read(Pass.Method, 0, ct));
            Assert.Equal("Passed", result.RootElement.GetProperty("results")[0].GetProperty("outcome").GetString());
            Assert.Empty(call.Request.AllowedCommands);
            Assert.Equal(ToolProfile.WorktreeRead, call.Request.Tools);
            return new(true, null, 0, 0, "{\"summary\":\"Omitted outcome\",\"findings\":[{\"severity\":\"must\",\"criterion\":\"AC1\",\"problem\":\"The result was omitted\"}]}");
        };
        var steps = new StepRunner(store, runner, workspace, new FactoryConfig(), _ => Task.CompletedTask);
        var implement = new ImplementStep([new NoChangesCheck(workspace, store), seed, new ReviewCheck(store, workspace, [])]);
        Assert.Null(await steps.RunAsync(implement, context, default));
        Assert.Equal(1, implements);
        Assert.Equal(1, seed.Calls);
        var saved = Assert.Single(await store.ListReviewsAsync(run.Id));
        Assert.True(saved.Approved);
        var finding = Assert.Single(saved.Findings);
        Assert.Equal(RuleSeverity.Should, finding.Severity);
        Assert.NotNull(finding.CriterionDemotionReason);
        Assert.Equal(2, runner.Requests.Count(r => r.Role == "review"));
        Assert.Single(runner.Requests, r => r.Prompt.Contains("<correction_data>"));
        Assert.Empty(await store.ListFeedbackAsync(run.Id, "implement", 1));
    }
}
