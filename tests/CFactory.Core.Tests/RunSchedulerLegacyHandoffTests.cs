using CFactory.Core;
using System.Text.Json;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData("cited", 9001L)]
    [InlineData("missing", 0L)]
    [InlineData("fallback", 9001L)]
    [InlineData("null", 9001L)]
    [InlineData("overlimit", 9001L)]
    [InlineData("ambiguous", 0L)]
    [InlineData("absent", 0L)]
    [InlineData("linked", 9001L)]
    [InlineData("linked-missing", 0L)]
    public async Task Legacy_feedback_selects_only_a_reliable_review_in_both_repair_requests(string scenario, long expected)
    {
        using var rules = new TempRules(("saved-value.md", "---\nkind: review\nseverity: must\n---\nKeep saved values."));
        await using var h = new Harness(startLoop: false, review: true, investigate: false,
            verify: BuildAndTest, maxAttempts: 2, rulesFolder: rules.Folder);
        var reject = Reject with { FinalText = """{"findings":[{"severity":"must","rule":"saved-value","problem":"The edited total is lost"}]}""" };
        ScriptWithCompleteRepairClaims(h, Ok, Ok, reject);
        h.Commands.On(Build, FakeCommand.Fail(1, "retry build"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        var other = h.Store.SeedRun("other", "other", RunState.Succeeded);
        await h.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Implement widget", "Current task", [], []),
            new TaskDraft("Implement widgets", "Similar task", [], []),
            new TaskDraft("Replacement widget", "Replacement task", [], [])]);
        await h.Store.SetTaskDoneAsync(run.Id, 2, FirstSha, ["similar.cs"]);
        await h.Store.SetTaskDoneAsync(run.Id, 3, FirstSha, ["replacement.cs"]);
        var finding = new ReviewFinding(RuleSeverity.Must, "rule\nwith ] bracket", "file.cs", 7, "matching", "assert it", "AC1");
        var decoy = finding with { Problem = "decoy" };
        if (scenario != "absent")
            await h.Store.AddReviewAsync(run.Id, new Review(1, 9001, false, "matching", [], [finding], Task: 1));
        if (scenario is "cited" or "ambiguous" or "linked")
            await h.Store.AddReviewAsync(run.Id, new Review(1, 9002, false, "decoy", [], [decoy], Task: 1));
        else if (scenario != "absent")
            await h.Store.AddReviewAsync(run.Id, new Review(2, 9002, false, "decoy", [], [decoy], Task: 1));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9003, false, "similar", [], [decoy], Task: 2));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9004, false, "replacement", [], [decoy], Task: 3));
        await h.Store.AddReviewAsync(other.Id, new Review(1, 9005, false, "other run", [], [decoy], Task: 1));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9006, false, "panel", [], [decoy], Task: 1) { Round = 1, Reviewer = "panel" });
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9007, false, "final", [], [decoy], Task: null));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9008, true, "approved", [], [decoy], Task: 1));
        var before = (await h.Store.ListReviewsAsync(run.Id)).ToArray();
        var details = scenario switch
        {
            "cited" => ReviewFeedback.Create(1, new ReviewVerdict("s", [finding]), [], 9001).Details,
            "linked" or "linked-missing" => ReviewFeedback.Create(1, new ReviewVerdict("s", [decoy]), [], 9002).Details,
            "missing" => "R9999-B1 [rule] file.cs\nProblem: missing",
            "null" => null,
            "overlimit" => "R9999-B1 [rule] file.cs\nProblem: " + new string('x', 1501),
            _ => "legacy prose"
        };
        var json = JsonSerializer.Serialize(new { attempt = 1, source = ReviewFeedback.Source, reason = ReviewFeedback.Reason,
            summary = "legacy rejection", details, changedFiles = Array.Empty<string>() });
        var feedback = AttemptFeedback.FromJson(json);
        if (scenario == "linked") feedback = feedback with { ReviewExecutionId = 9001 };
        if (scenario == "linked-missing") feedback = feedback with { ReviewExecutionId = 9999 };
        var originalFeedback = feedback.ToJson();
        await h.Store.AddFeedbackAsync(run.Id, "implement", feedback, 1);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(expected == 0 ? new[] { "implement", "implement" } : ["implement", "implement", "review"], h.Runner.Requests.Select(r => r.Role));
        if (expected == 0)
        {
            var gate = Assert.Single(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Source == ReviewCheck.HandoffSource);
            Assert.Contains("unavailable or ambiguous", gate.Feedback.Details);
        }
        foreach (var request in h.Runner.Requests.Take(2))
        {
            Assert.Contains("legacy rejection", request.Prompt);
            var history = request.Prompt.Split("<previous_attempts>")[1].Split("</previous_attempts>")[0];
            using var historyJson = JsonDocument.Parse(history);
            var saved = historyJson.RootElement.EnumerateArray().Single(e => e.GetProperty("reason").GetString() == ReviewFeedback.Reason);
            Assert.Equal(originalFeedback, AttemptFeedback.FromJson(saved.GetRawText()).ToJson());
            if (expected == 0)
            {
                Assert.Contains("<task_review_unavailable>", request.Prompt);
                Assert.Contains(scenario is "missing" or "linked-missing" ? "execution 9999" : "attempt 1", request.Prompt);
                Assert.Contains("completeness cannot be checked", request.Prompt);
                Assert.DoesNotContain("<task_review_checklist>", request.Prompt);
            }
            else
            {
                var checklist = request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0];
                using var doc = JsonDocument.Parse(checklist);
                var item = Assert.Single(doc.RootElement.EnumerateArray());
                Assert.Equal($"R{expected}-B1", item.GetProperty("id").GetString());
                Assert.Equal(finding, JsonSerializer.Deserialize<ReviewFinding>(item.GetProperty("finding").GetRawText(),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
                Assert.DoesNotContain("decoy", checklist);
            }
        }
        Assert.Contains("retry build", h.Runner.Requests[1].Prompt);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Failed, tasks.Single(t => t.Number == 1).State);
        Assert.Equal(TaskState.Done, tasks.Single(t => t.Number == 2).State);
        Assert.Equal(TaskState.Done, tasks.Single(t => t.Number == 3).State);
        var originalRow = (await h.Store.ListFeedbackAsync(run.Id, "implement", task: 1))
            .First(f => f.Feedback.Reason == ReviewFeedback.Reason).Feedback;
        Assert.Equal(originalFeedback, originalRow.ToJson());
        if (scenario is not ("linked" or "linked-missing"))
            Assert.DoesNotContain("reviewExecutionId", originalRow.ToJson());
        var after = await h.Store.ListReviewsAsync(run.Id);
        foreach (var original in before)
            Assert.Equal(JsonSerializer.Serialize(original), JsonSerializer.Serialize(after.Single(r => r.ExecutionId == original.ExecutionId)));
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }
}
