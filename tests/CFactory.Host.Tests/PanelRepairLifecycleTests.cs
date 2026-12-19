using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    private const string ContractMethod = "Demo.Tests.Contract";
    private const string AddedMethod = "Demo.Tests.Regression";

    [Theory]
    [InlineData("changed")]
    [InlineData("unchanged")]
    [InlineData("unplanned")]
    [InlineData("missing-report")]
    [InlineData("empty")]
    [InlineData("unknown-producer")]
    [InlineData("duplicate")]
    [InlineData("review-gap")]
    [InlineData("second-edit")]
    public async Task Repair_review_observes_only_its_own_pass_before_final_panel(string scenario)
    {
        await using var h = new Harness(testSuite: true, maxAttempts: 3);
        var answer = h.Runner.Handler!;
        var unplanned = scenario is "unplanned" or "empty";
        var invalidReport = scenario is "missing-report" or "empty" or "unknown-producer" or "duplicate";
        var edits = 0;
        var taskReviews = 0;
        var lookups = new List<string>();
        var planned = Investigation.Replace("\"check\":\"test\"", """
            "check":"test","verification":{"risk":"boundary","existingEvidence":"unknown","gaps":"missing","level":"unit","ownership":"Initial work"}
            """).Replace("\"description\":\"Implement\"",  """
            "description":"Implement","evidence":{"criterion":"AC2","condition":"existing contract","expected":"passes",
            "requiredCases":[{"project":"Demo.csproj","method":"Demo.Tests.Contract"}]}
            """);
        h.PanelResponse = (name, round) => name == "acceptance" ? Acceptance(true) : name != "code-quality" || round > 1 ? Pass : """
            {"summary":"check boundaries","findings":[
            {"severity":"must","file":"Cases.cs","line":8,"criterion":"AC2","repairTest":"Demo.Tests.Regression","problem":"first boundary","fix":"Assert.\nDecision rule: left\nCase: low\nExpected: zero\nProof: Proof target: low; Proof boundary: before return"},
            {"severity":"must","file":"Cases.cs","line":9,"criterion":"AC2","repairTest":"Demo.Tests.Regression","problem":"second boundary","fix":"Assert.\nDecision rule: right\nCase: high\nExpected: one\nProof: Proof target: high; Proof boundary: after return"}]}
            """;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && !unplanned) return new AgentResult(true, null, 2, 1, planned);
            if (request.Role == "implement" && ++edits > 1)
            {
                h.Workspaces.ChangedFiles = scenario == "unchanged" ? [[]] : [["Cases.cs"]];
                if (scenario != "unchanged") h.Workspaces.CommitSha = new string('b', 40);
            }
            if (request.Role == "review" && !IsPanel(request) && ++taskReviews > 1)
            {
                lookups.Add(await request.ReadTestResults!(AddedMethod, 0, ct));
                if (scenario == "review-gap") return new AgentResult(true, null, 2, 1, """
                    {"summary":"blocked","findings":[{"severity":"must","problem":"missing individual outcome for Other","missingExecutionEvidence":true},{"severity":"must","problem":"separate test defect"}]}
                    """);
                if (scenario == "second-edit" && taskReviews == 2) return new AgentResult(true, null, 2, 1, QualityFail);
            }
            return await answer(call, index, ct);
        };
        h.Commands.Choose = request =>
        {
            if (!request.Args.Contains("--results-directory") || scenario == "missing-report" && edits > 1) return FakeCommand.Pass();
            var dir = request.WorkingDirectory;
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "Demo.csproj"), "<Project />");
            var dll = Path.Combine(dir, "Demo.dll");
            File.WriteAllBytes(dll, [(byte)edits]);
            if (scenario == "empty") ConfiguredTestReport.Write(request, dll);
            else if (edits > 1 && scenario == "duplicate") ConfiguredTestReport.Write(request, dll,
                (ContractMethod, ContractMethod, "Passed"), (AddedMethod, AddedMethod, "Passed"), (AddedMethod, AddedMethod, "Passed"));
            else ConfiguredTestReport.Write(request, edits > 1 && scenario == "unknown-producer" ? Path.Combine(dir, "Unknown.dll") : dll,
                (ContractMethod, ContractMethod, "Passed"), (AddedMethod, $"{AddedMethod}(edit: {edits})", "Passed"));
            return FakeCommand.Pass();
        };
        var run = await h.BeginAsync();
        await EventuallyAsync(async () => (await h.Store.GetRunAsync(run.Id))!.State is not (RunState.Queued or RunState.Running));
        run = (await h.Store.GetRunAsync(run.Id))!;
        var stopped = invalidReport || scenario == "review-gap";
        Assert.True(run.State == (stopped ? RunState.Failed : RunState.Succeeded), $"{run.State}: {run.FailureReason}");
        await using var db = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await db.InitializeAsync();
        var repair = Assert.Single(await db.ListTasksAsync(run.Id), t => t.FixRound == 1);
        Assert.Equal(2, (await db.GetPanelRepairAssignmentAsync(run.Id, repair.Number))!.Findings.Count);
        if (unplanned) Assert.Null(repair.Evidence);
        else Assert.Equal(ContractMethod, Assert.Single(repair.Evidence!.RequiredCases!).Method);
        Assert.Equal(scenario == "second-edit" ? 3 : 2, edits);
        Assert.Equal(invalidReport ? 0 : edits - 1, lookups.Count);
        for (var i = 0; i < lookups.Count; i++)
        {
            Assert.Contains($"edit: {i + 2}", lookups[i]);
            Assert.DoesNotContain($"edit: {i + 1}", lookups[i]);
            Assert.Contains("Demo.csproj", lookups[i]);
            Assert.Contains($"edit: {i + 2}", h.Runner.Requests.Where(r => r.Role == "review" && !IsPanel(r)).ElementAt(i + 1).Prompt);
        }
        var reviews = await db.ListReviewsAsync(run.Id);
        Assert.Equal(!stopped, reviews.Any(r => r.Round == 2));
        Assert.DoesNotContain(await db.ListExecutionsAsync(run.Id), e => e.Stage is "handoff-correction" or "replan");
        if (stopped)
        {
            Assert.True((await db.ListFeedbackAsync(run.Id, "implement", repair.Number)).Last().Feedback.Routing!.Stop);
            if (scenario == "review-gap") Assert.Contains(reviews, r => r.Task == repair.Number && !r.Approved && r.Findings.Count == 2 && r.Findings[0].MissingExecutionEvidence);
        }
        else
        {
            Assert.Equal(scenario == "unchanged" ? 1 : 2, h.Workspaces.CommitMessages.Count);
            var final = (await db.ListFinalVerificationsAsync(run.Id)).Last();
            Assert.Equal(run.CommitSha, final.CandidateSha);
            Assert.True(final.Completed);
            Assert.Contains(await db.ListOutputAsync(final.ExecutionId), o => o.Kind == "final-test-evidence" && o.Text.Contains($"edit: {(scenario == "unchanged" ? 1 : edits)}"));
        }
    }
}
