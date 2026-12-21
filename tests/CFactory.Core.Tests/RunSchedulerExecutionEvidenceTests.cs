using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    private const string PrefixPlan = """
        {"summary":"Exact running balances","criteria":[{"id":"AC1","text":"Check signed prefixes","check":"test"}],"gaps":[],
        "tasks":[{"title":"Running","description":"Verify signed prefixes","criteria":["AC1"]}]}
        """;

    private static void WriteReviewReport(CommandRequest request)
    {
        if (!request.Args.Contains("--results-directory")) return;
        Directory.CreateDirectory(request.WorkingDirectory);
        File.WriteAllText(Path.Combine(request.WorkingDirectory, "Tests.csproj"), "<Project />");
        var dll = Path.Combine(request.WorkingDirectory, "Tests.dll");
        File.WriteAllBytes(dll, [1]);
        ConfiguredTestReport.Write(request, dll, ("Tests.Prefix", "Tests.Prefix(upper)", "Passed"),
            ("Tests.Prefix", "Tests.Prefix(lower)", "Passed"), ("Tests.Input", "Tests.Input", "Passed"));
    }

    [Fact]
    public async Task Ordinary_test_criterion_without_named_requests_exposes_actual_theory_rows_to_review()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        Answer(h, Ok with { FinalText = PrefixPlan }, (call, _, _) => Task.FromResult(call.Request.Role != "review"
            ? Ok : IsFinalReview(call.Request) ? FinalApprove : Approve));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var review = Assert.Single(RequestsOf(h, "review"), r => !IsFinalReview(r));
        var lookup = review.ReadTestResults;
        Assert.NotNull(lookup);
        using var rows = JsonDocument.Parse(await lookup("Tests.Prefix", 0, default));
        Assert.Equal("observed", rows.RootElement.GetProperty("status").GetString());
        Assert.Equal(2, rows.RootElement.GetProperty("results").GetArrayLength());
        var results = rows.RootElement.GetProperty("results").GetRawText();
        Assert.Contains("Tests.Prefix(upper)", results);
        Assert.Contains("Tests.Prefix(lower)", results);
        Assert.Contains("factory_test_results", review.Prompt);
        Assert.Contains("execution-evidence", review.Prompt);
        Assert.Contains("not-observed", await lookup("Tests.NeverRan", 0, default));
        Assert.Contains(await OutputOf(h.Store, Assert.Single(await Implements(h.Store, run.Id))),
            e => e.Kind == "task-test-evidence" && e.Text.Contains("Tests.Input"));
    }

    [Fact]
    public async Task Aggregate_success_without_a_trustworthy_report_cannot_reach_review()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        Answer(h, Ok with { FinalText = PrefixPlan });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Empty(RequestsOf(h, "review"));
        Assert.Contains("untrusted or unavailable report", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    private const string MissingRows = """
        {"summary":"Missing rows","findings":[{"severity":"must","criterion":"AC1","problem":"The aggregate pass omits the upper row.",
          "missingExecutionEvidence":true,"criterionEvidence":{"kind":"execution-evidence","trigger":"Tests.Prefix(upper)","failure":"No recorded outcome"}}]}
        """;

    [Theory]
    [InlineData("execution")]
    [InlineData("missing-execution-evidence")]
    [InlineData("execution-evidence")]
    public async Task Missing_execution_blocks_without_writer_retry_and_only_unknown_kinds_need_a_second_review(string kind)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        var missing = MissingRows.Replace("Tests.Prefix(upper)", "Tests.NeverRan");
        var calls = 0;
        Answer(h, Ok with { FinalText = PrefixPlan }, (call, _, _) => Task.FromResult(call.Request.Role != "review" ? Ok :
            Approve with { FinalText = ++calls == 1 ? missing.Replace("execution-evidence", kind) : missing }));
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Single(await Implements(h.Store, run.Id));
        var requests = RequestsOf(h, "review");
        Assert.Equal(kind == "execution-evidence" ? 1 : 2, requests.Count);
        if (requests.Count == 2)
        {
            Assert.Contains("Check missingExecutionEvidence", requests[1].Prompt);
            Assert.DoesNotContain("Tests.NeverRan", requests[1].Prompt);
        }
        var saved = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.False(saved.Approved);
        var blocker = Assert.Single(saved.Findings);
        Assert.True(blocker.MissingExecutionEvidence);
        Assert.Equal("execution-evidence", blocker.CriterionEvidence?.Kind);
        Assert.Contains("Required factory execution evidence is unavailable", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }

    [Fact]
    public void Mixed_verdict_keeps_separate_defect_execution_and_supplied_rule_blockers()
    {
        var verdict = MissingRows.Replace("\"findings\":[", """
            "findings":[{"severity":"must","criterion":"AC2","problem":"Wrong order",
              "criterionEvidence":{"kind":"defect","trigger":"two prefixes","failure":"reversed"}},
              {"severity":"must","rule":"preserve","problem":"Fixture result unavailable","missingExecutionEvidence":true},
            """);
        var parsed = ReviewVerdict.ParseFirst(verdict, [new Rule("preserve", RuleKind.Coding, RuleSeverity.Must, [], [], "")],
            new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Test, ["AC2"] = CriterionCheck.Review });
        Assert.NotNull(parsed);
        Assert.False(parsed.Approved);
        Assert.Equal([false, true, true], parsed.Findings.Select(f => f.MissingExecutionEvidence));
        Assert.Equal(["criterion", "rule", "criterion"], parsed.Findings.Select(f => f.Grounding));
    }

    [Fact]
    public void Execution_ground_requires_a_scoped_test_and_complete_unique_case()
    {
        var test = new Dictionary<string, CriterionCheck> { ["AC1"] = CriterionCheck.Test };
        foreach (var check in new[] { CriterionCheck.Manual, CriterionCheck.Review })
            Assert.Null(ReviewVerdict.ParseFirst(MissingRows, [], new Dictionary<string, CriterionCheck> { ["AC1"] = check }));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("AC1", "AC2"), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("\"missingExecutionEvidence\":true,", ""), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("true", "false"), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("No recorded outcome", " "), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("Tests.Prefix(upper)", ""), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("\"kind\":", "\"kind\":\"unknown\",\"kind\":"), [], test));
        Assert.Null(ReviewVerdict.ParseFirst(MissingRows.Replace("\"must\"", "\"should\""), [], test));
    }
}
