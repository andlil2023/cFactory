using CFactory.Core;
using System.Text.Json;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(9001L)]
    [InlineData(9999L)]
    [InlineData(9002L)]
    [InlineData(9003L)]
    [InlineData(9004L)]
    [InlineData(9005L)]
    [InlineData(9006L)]
    public async Task Captured_repair_uses_only_the_explicit_matching_review(long linkedExecution)
    {
        await using var h = new Harness(startLoop: false, review: true, investigate: false,
            verify: BuildAndTest, maxAttempts: 2);
        ScriptWithCompleteRepairClaims(h, Ok, Ok, StillFails(9001));
        h.Commands.On(Build, FakeCommand.Fail(1, "retry build"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        var other = h.Store.SeedRun("other", "other", RunState.Succeeded);
        await h.Store.AddTasksAsync(run.Id, 1,
        [
            new TaskDraft("Implement widget", "Current task", [], []),
            new TaskDraft("Implement widgets", "Similarly titled task", [], []),
            new TaskDraft("Replacement widget task", "Replacement task", [], [])
        ]);
        await h.Store.SetTaskDoneAsync(run.Id, 2, FirstSha, ["similar.cs"]);
        await h.Store.SetTaskDoneAsync(run.Id, 3, FirstSha, ["replacement.cs"]);
        var finding = new ReviewFinding(RuleSeverity.Must, "rule", "file.cs", 7, "matching", "assert it", "AC1");
        var decoy = finding with { Problem = "decoy" };
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9001, false, "matching", [], [finding], Task: 1));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9002, false, "similar task", [], [decoy], Task: 2));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9003, false, "replacement task", [], [decoy], Task: 3));
        await h.Store.AddReviewAsync(other.Id, new Review(1, 9004, false, "other run", [], [decoy], Task: 1));
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9005, false, "panel", [], [decoy], Task: 1) { Round = 1, Reviewer = "panel" });
        await h.Store.AddReviewAsync(run.Id, new Review(1, 9006, false, "final", [], [decoy], Task: null));
        await h.Store.AddFeedbackAsync(run.Id, "implement",
            new AttemptFeedback(1, ReviewFeedback.Source, ReviewFeedback.Reason, "old rejection", "old display", [])
                { ReviewExecutionId = linkedExecution }, 1);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal(linkedExecution == 9001 ? 3 : 2, h.Runner.Requests.Count);
        Assert.Equal(linkedExecution == 9001 ? new[] { "implement", "implement", "review" } : ["implement", "implement"], h.Runner.Requests.Select(r => r.Role));
        if (linkedExecution != 9001)
            Assert.Single(await h.Store.ListFeedbackAsync(run.Id), f => f.Feedback.Source == ReviewCheck.HandoffSource);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Failed, tasks.Single(t => t.Number == 1).State);
        Assert.Equal(TaskState.Done, tasks.Single(t => t.Number == 2).State);
        Assert.Equal(TaskState.Done, tasks.Single(t => t.Number == 3).State);
        var prompt = h.Runner.Requests[1].Prompt;
        Assert.Contains("retry build", prompt);
        Assert.Contains("old display", prompt);
        if (linkedExecution != 9001)
        {
            Assert.Contains("<task_review_unavailable>", prompt);
            Assert.DoesNotContain("<task_review_checklist>", prompt);
        }
        else
        {
            var json = prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0];
            using var doc = JsonDocument.Parse(json);
            var entry = Assert.Single(doc.RootElement.EnumerateArray());
            Assert.Equal("R9001-B1", entry.GetProperty("id").GetString());
            Assert.Equal(finding, JsonSerializer.Deserialize<ReviewFinding>(entry.GetProperty("finding").GetRawText(),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            foreach (var id in new[] { 9002, 9003, 9004, 9005, 9006 }) Assert.DoesNotContain($"R{id}-B1", json);
        }
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }
}
