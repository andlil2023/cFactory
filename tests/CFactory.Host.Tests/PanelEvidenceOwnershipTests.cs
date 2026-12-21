using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Missing_factory_proof_cannot_be_assigned_to_a_writer_even_with_a_concurrent_code_blocker(bool criterion, bool finding)
    {
        await using var h = new Harness();
        h.PanelResponse = (name, _) => name switch
        {
            "acceptance" => JsonSerializer.Serialize(new
            {
                summary = "Required row not established",
                criteria = new[] { new { id = "AC2", met = false, reason = "No outcome", missingExecutionEvidence = criterion } },
                findings = finding ? new[] { new { severity = "must", problem = "Required test has no recorded outcome", missingExecutionEvidence = true } } : []
            }),
            "code-quality" => QualityFail,
            _ => Pass
        };
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Contains("Missing factory execution evidence", run.FailureReason);
        Assert.Single(h.Runner.Requests, r => r.Role == "implement");
        Assert.Contains(h.Runner.Requests, r => IsPanel(r) && r.Prompt.Contains("missingExecutionEvidence:true"));
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var review = Assert.Single(await reopened.ListReviewsAsync(run.Id), r => r.Reviewer == "acceptance");
        Assert.Equal(criterion, Assert.Single(review.Criteria).MissingExecutionEvidence);
        Assert.Equal(finding, review.Findings.Any(f => f.MissingExecutionEvidence));
        Assert.Empty(await reopened.ListReviewDecisionsAsync(run.Id));
        Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await reopened.ListTasksAsync(run.Id));
    }

    [Theory]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 1)]
    [InlineData("Demo.OrderTests.Other", "Orders.cs", "AC2", 2)]
    [InlineData("Demo.OrderTests.PreservesInput", "Other.cs", "AC2", 2)]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC3", 2)]
    [InlineData("PreservesInput", "Orders.cs", "AC2", 2)]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 1, "; weights = [2, 5]", "; input unchanged")]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 2, "; weights = [2, 5]", "; Expected: changed")]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 2, "; Case: other", "; input unchanged")]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 2, "", "; input unchanged; Proof boundary: later")]
    [InlineData("Demo.OrderTests.PreservesInput", "Orders.cs", "AC2", 2, "", "; input unchanged", false)]
    public async Task Shared_assertion_target_batches_edits_without_losing_independent_panel_obligations(
        string method, string file, string criterion, int expectedTasks,
        string caseDetail = "", string expectedDetail = "", bool includeCase = true)
    {
        await using var h = new Harness();
        h.PanelResponse = (name, round) =>
        {
            if (round > 1 || name == "ui") return name == "acceptance" ? Acceptance(true) : Pass;
            var acceptance = name == "acceptance";
            var trigger = acceptance || includeCase ? $"Case: {name} case{(acceptance ? "" : caseDetail)}\n" : "";
            return JsonSerializer.Serialize(new
            {
                summary = "Missing input check",
                findings = new[] { new { severity = "must", file = acceptance ? "Orders.cs" : file,
                    line = acceptance ? 34 : 33, criterion = acceptance ? "AC2" : criterion,
                    repairTest = acceptance ? "Demo.OrderTests.PreservesInput" : method,
                    problem = $"Missing snapshot {name}",
                    fix = $"Add an assertion.\nDecision rule: Keep inputs unchanged ({name})\n{trigger}Expected: unchanged{(acceptance ? "" : expectedDetail)}\nProof: Proof target: {name} observation; Proof boundary: before the next call" } },
                criteria = acceptance ? new[] { new { id = "AC2", met = false, reason = "Check each call" } } : null
            });
        };
        var run = await h.ExecuteAsync(RunState.Succeeded);
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var repairs = (await reopened.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).ToArray();
        Assert.Equal(expectedTasks, repairs.Length);
        Assert.Equal(1 + expectedTasks, h.Runner.Requests.Count(r => r.Role == "implement"));
        var reviews = await reopened.ListReviewsAsync(run.Id);
        var ids = reviews.Where(r => r.Round == 1 && r.Findings.Count > 0).Select(r => $"{r.Id}:0").ToArray();
        Assert.Equal(2, ids.Length);
        var owners = new List<string>();
        foreach (var task in repairs)
        {
            var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, task.Number));
            owners.AddRange(assignment.Findings);
            Assert.Single(assignment.CriterionContext);
            if (expectedTasks == 1)
            {
                Assert.Contains("Missing snapshot acceptance", task.Description);
                Assert.Contains("Missing snapshot code-quality", task.Description);
                Assert.Contains("acceptance case", task.Description);
                Assert.Contains($"code-quality case{caseDetail}", task.Description);
                Assert.Contains($"Expected: unchanged{expectedDetail}", task.Description);
            }
        }
        Assert.Equal(ids.Order(), owners.Order());
        Assert.Equal(new[] { "acceptance", "code-quality" }, reviews.Where(r => r.Round == 2).Select(r => r.Reviewer).Order());
        Assert.All(reviews.Where(r => r.Round == 2), r => Assert.True(r.Approved));
    }

    [Fact]
    public void Contradictory_or_malformed_factory_claims_never_authorize_approval()
    {
        Assert.Null(FinalReviewVerdict.Parse("""{"criteria":[{"id":"AC2","met":true,"missingExecutionEvidence":true}],"findings":[]}""", ["AC2"], []));
        Assert.Null(PanelVerdict.Parse("""{"findings":[{"severity":"should","problem":"x","missingExecutionEvidence":true}]}""", []));
        Assert.Null(PanelVerdict.Parse("""{"findings":[{"severity":"must","problem":"x","missingExecutionEvidence":"true"}]}""", []));
        Assert.Null(PanelVerdict.Parse("""{"findings":[{"severity":"must","problem":"x","missingExecutionEvidence":true,"missingExecutionEvidence":false}]}""", []));
    }
}
