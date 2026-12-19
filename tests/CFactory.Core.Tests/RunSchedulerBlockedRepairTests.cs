using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Repeated_blocked_ids_stop_before_verification_with_budget_left(bool pi, bool unchanged)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxReplans: 2, pi: pi ? new PiConfig { DefaultModel = "model" } : null);
        h.Workspaces.BlockedTree = unchanged ? "repair-tree" : null;
        h.Workspaces.ReviewedTree = "original-review-tree";
        h.Workspaces.ChangedFiles = [["one.cs", "two.cs"]];
        string? blockedAnswer = null;
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Ok with { FinalText = JsonSerializer.Serialize(new { summary = "three findings",
                findings = Enumerable.Range(1, 3).Select(i => new { severity = "must", problem = $"problem {i}", origin = "regression", regression = TestRegression(i) }) }) };
            Assert.InRange(index, 2, 3);
            var prefix = $"R{(await Reviews(h.Store, 1))[0].Id}-B";
            Assert.Contains("'not implemented', 'tests missing'", call.Request.Prompt);
            Assert.Contains("Continue implementing that work", call.Request.Prompt);
            if (index == 3)
            {
                using var pass = History(call.Request.Prompt);
                Assert.Equal(blockedAnswer, pass.RootElement.GetProperty("finalText").GetString());
                Assert.Equal(new[] { "one.cs", "two.cs" }, pass.RootElement.GetProperty("paths").EnumerateArray().Select(p => p.GetProperty("path").GetString()));
                var history = call.Request.Prompt.Split("<previous_attempts>")[1].Split("</previous_attempts>")[0];
                using var json = JsonDocument.Parse(history);
                var rejection = json.RootElement.EnumerateArray().Last();
                Assert.Contains("Implement", rejection.GetProperty("summary").GetString());
                Assert.Equal([prefix + "1", prefix + "3"], rejection.GetProperty("blockedIds").EnumerateArray().Select(e => e.GetString()));
            }
            int[] order = index == 2 ? [1, 2, 3] : [3, 2, 1];
            var answer = JsonSerializer.Serialize(new { dispositions = order.Select(i => new
            {
                id = prefix + i, status = i == 2 ? "disputed" : "blocked", justification = "Already handled",
                impediment = $"Decision unavailable (report {index})"
            }) });
            if (index == 2) blockedAnswer = answer;
            return Ok with { FinalText = answer };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(["implement", "review", "implement", "implement"], h.Runner.Requests.Select(r => r.Role));
        Assert.Equal(3, (await Implements(h.Store, run.Id)).Count);
        Assert.Single(await Reviews(h.Store, run.Id));
        // Only the first implementation was verified. The blocked response gets no full checks.
        Assert.Equal(2, h.Commands.Requests.Count);
        var gates = (await h.Store.ListFeedbackAsync(run.Id)).Where(f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason).ToArray();
        Assert.Equal([2, 3], gates.Select(f => f.Feedback.Attempt));
        Assert.Contains("Decision unavailable", gates[0].Feedback.Details);
        // Only the unchanged rows supply comparable blocked-candidate trees.
        Assert.Equal(unchanged ? "unchanged" : "unavailable", gates[1].Feedback.BlockedComparison);
        Assert.Null(gates[1].Feedback.BlockedRepairDelta);
        Assert.Contains(unchanged ? "comparison: unchanged" : "comparison: unavailable", gates[1].Feedback.Summary);
        if (unchanged) Assert.Equal("repair-tree", gates[0].Feedback.BlockedCandidateTree);
        var failed = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Contains("same blocked IDs", failed.FailureReason);
        Assert.Contains(unchanged ? "comparison: unchanged" : "comparison: unavailable", failed.FailureReason);
        Assert.Null(failed.CommitSha);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.DoesNotContain("remove", h.Workspaces.Calls);
        Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id)).State);
    }

    [Fact]
    public async Task Repeated_blockage_stops_for_operator_without_reopening_completed_tasks()
    {
        await using var h = new Harness(startLoop: false, review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxReplans: 2);
        var run = await h.SubmitRepoRunAsync();
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Accepted", "Already delivered", [], []), new TaskDraft("Repair", "Remaining work", [], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, FirstSha, ["accepted.cs"]);
        var done = (await h.Store.ListTasksAsync(run.Id))[0];
        var finding = new ReviewFinding(RuleSeverity.Must, null, "repair.cs", 1, "Unresolved", "Supply evidence");
        var source = new Review(1, 9001, false, "reject", [], [finding], Task: 2);
        await h.Store.AddReviewAsync(run.Id, source);
        var savedReview = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        await h.Store.AddFeedbackAsync(run.Id, "implement", ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 9001), 2);
        // A report on another task must not count towards this task's consecutive rejections.
        await h.Store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, ReviewCheck.HandoffSource,
            ReviewCheck.BlockedHandoffReason, "Prior report", "", []) with { BlockedIds = ["R9001-B1"] }, 1);
        var blocked = Ok with { FinalText = Claim("R9001-B1", "blocked") };
        h.Runner.AnswersInvestigation = false;
        h.Runner.Script(blocked, blocked, Replanned("""{"solvable":false,"reason":"Needs a decision."}"""));
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(done, (await h.Store.ListTasksAsync(run.Id))[0]);
        Assert.Equal(savedReview, Assert.Single(await h.Store.ListReviewsAsync(run.Id)));
        Assert.Equal(2, h.Runner.Requests.Count(r => r.Role == "implement"));
        Assert.Empty(h.Commands.Requests);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Contains("R9001-B1: Unresolved", await ReasonOf(h, run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.Equal([1, 2, 2], (await h.Store.ListStoredFeedbackAsync(run.Id))
            .Where(f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason).Select(f => f.Task));
    }

    [Fact]
    public async Task A_blockage_in_the_inner_repair_skips_subsequent_checks_and_preserves_prior_failure_feedback()
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 4, maxVerifyRepairs: 3, maxReplans: 2);
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "compiler failure"), FakeCommand.Pass());
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 2) return CompleteRepairClaims(call.Request, Ok);
            if (index == 4) return CompleteRepairClaims(call.Request, Ok);
            if (index == 5) return Approve;
            Assert.Equal(3, index);
            var id = $"R{(await Reviews(h.Store, 1))[0].Id}-B1";
            return Ok with { FinalText = Claim(id, "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(6, h.Runner.Requests.Count);
        Assert.Equal(5, h.Commands.Requests.Count); // First build/test; second build failed; successful outer retry build/test.
        var feedback = await h.Store.ListFeedbackAsync(run.Id);
        Assert.Single(feedback, f => f.Feedback.Source == "build");
        Assert.Single(feedback, f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        Assert.Equal([1, 3], (await Reviews(h.Store, run.Id)).Select(r => r.Attempt));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changed_blocked_set_or_corrected_reviewable_handoff_allows_progress(bool malformed)
    {
        await using var h = new Harness(review: true, investigate: false, maxAttempts: 6);
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Ok with { FinalText = """{"summary":"two findings","findings":[{"severity":"must","problem":"A","origin":"regression","regression":{"trigger":"Save an order with one item","failure":"Reload shows a zero total"}},{"severity":"must","problem":"B","origin":"regression","regression":{"trigger":"Delete an existing order","failure":"Reload still lists the deleted order"}}]}""" };
            if (index == 3 && malformed) return Ok with { FinalText = "{}" };
            if (malformed && index == 4) return CompleteRepairClaims(call.Request, Ok);
            if (!malformed && index == 5) return CompleteRepairClaims(call.Request, Ok);
            if (index == (malformed ? 5 : 6)) return Approve;
            var prefix = $"R{(await Reviews(h.Store, 1))[0].Id}-B";
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new object[]
            {
                new { id = prefix + "1", status = "blocked", impediment = "Missing decision" },
                new { id = prefix + "2", status = index == 3 ? "blocked" : "disputed", justification = "Already handled", impediment = "Missing decision" }
            } }) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal([1, malformed ? 3 : 5], (await Reviews(h.Store, run.Id)).Select(r => r.Attempt));
        Assert.Equal(malformed ? 1 : 3, (await h.Store.ListFeedbackAsync(run.Id)).Count(f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("stale")]
    [InlineData("commentary")]
    public async Task Only_valid_authoritative_dispositions_can_declare_blockage(string kind)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 2);
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            var id = $"R{(await Reviews(h.Store, 1))[0].Id}-B1";
            if (index == 2)
            {
                await call.OnOutput(new AgentOutput("text", Claim(id, "blocked")));
                return kind switch
                {
                    "malformed" => Ok with { FinalText = "{\"dispositions\":[{\"status\":\"blocked\"}]}" },
                    "stale" => Ok with { FinalText = Claim("R9999-B1", "blocked") },
                    _ => CompleteRepairClaims(call.Request, Ok)
                };
            }
            return Approve;
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, kind == "commentary" ? RunState.Succeeded : RunState.Failed);
        Assert.Equal(kind == "commentary" ? 4 : 2, h.Commands.Requests.Count);
        var feedback = await h.Store.ListFeedbackAsync(run.Id);
        Assert.DoesNotContain(feedback, f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        if (kind != "commentary") Assert.Single(feedback, f => f.Feedback.Reason == ReviewCheck.CorrectionExhausted);
        Assert.Equal(kind == "commentary" ? 2 : 1, (await Reviews(h.Store, run.Id)).Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_panel_fix_requires_panel_dispositions_on_first_dispatch(bool fixRound)
    {
        await using var h = new Harness(startLoop: false, review: true, investigate: false, verify: BuildAndTest);
        var run = await h.SubmitRepoRunAsync();
        if (fixRound)
        {
            h.Commands.Choose = request =>
            {
                if (request.Args.Contains("--results-directory"))
                {
                    Directory.CreateDirectory(request.WorkingDirectory);
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "Tests.csproj"), "<Project />");
                    var binary = Path.Combine(request.WorkingDirectory, "Tests.dll");
                    File.WriteAllBytes(binary, [1]);
                    ConfiguredTestReport.Write(request, binary, ("Tests.Check", "Tests.Check", "Passed"));
                }
                return FakeCommand.Pass();
            };
            var finding = new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "old problem", "fix");
            var panel = await h.Store.AddReviewAsync(run.Id, new Review(1, 9000, false, "panel", [], [finding])
                { Reviewer = "code-quality", Round = 1 });
            await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Fix", "Fix panel findings", [], [], FixRound: 1)
                { PanelAssignment = new PanelRepairAssignment([$"{panel}:0"], []) }]);
            await h.Store.AddReviewAsync(run.Id, new Review(1, 9001, false, "old rejection", [], [finding], Task: 1));
            await h.Store.AddFeedbackAsync(run.Id, "implement", ReviewFeedback.Create(1, new ReviewVerdict("reject", [finding]), [], 9001), 1);
        }
        h.Runner.Handler = (call, index, _) => Task.FromResult(index == 0
            ? Ok with { FinalText = fixRound ? PanelReply.Success(call.Request) : Claim("R9001-B1", "blocked") }
            : Approve);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Equal(["implement", "review"], h.Runner.Requests.Select(r => r.Role));
        var prompt = h.Runner.Requests[0].Prompt;
        if (fixRound) Assert.Equal(["1:0", "R9001-B1"], PanelReply.Ids(h.Runner.Requests[0]));
        else
        {
            Assert.DoesNotContain("<task_review_checklist>", prompt);
            Assert.DoesNotContain("\"dispositions\"", prompt);
        }
        Assert.DoesNotContain(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
    }

    [Fact]
    public async Task Blocked_preflight_cannot_mask_a_tampered_workspace()
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 3);
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            h.Workspaces.Throws["verify"] = new WorkspaceException("workspace tampered during implementation");
            return Ok with { FinalText = Claim($"R{(await Reviews(h.Store, 1))[0].Id}-B1", "blocked") };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Contains("workspace tampered", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.DoesNotContain(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Reason == ReviewCheck.BlockedHandoffReason);
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Single(await Reviews(h.Store, run.Id));
    }
}
