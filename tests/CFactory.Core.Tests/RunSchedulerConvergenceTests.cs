using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Unfinished_proof_uses_only_remaining_outer_slots_and_keeps_the_review(bool finish)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 3, maxVerifyRepairs: 2, maxReplans: 1);
        h.Workspaces.Snapshots = ["initial", "partial", "complete"];
        var counts = new List<int>();
        h.Runner.Handler = async (call, index, _) =>
        {
            counts.Add(h.Commands.Requests.Count);
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 4) return Approve;
            var id = $"R{Assert.Single(await Reviews(h.Store, 1)).Id}-B1";
            Assert.Contains("status unfinished", call.Request.Prompt);
            Assert.Contains(id, call.Request.Prompt.Split("<task_review_checklist>")[1]);
            if (index == 3)
            {
                Assert.Contains("assert the persisted discount", call.Request.Prompt);
                Assert.Contains("Finish the missing change", call.Request.Prompt);
                if (finish) return Ok with { FinalText = Claim(id) };
            }
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] {
                new { id, status = "unfinished", justification = "Still need to assert the persisted discount" }
            } }) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, finish ? RunState.Succeeded : RunState.Failed);
        Assert.Equal(finish ? new[] { 0, 2, 2, 2, 4 } : [0, 2, 2, 2], counts);
        Assert.Equal(3, (await Implements(h.Store, run.Id)).Count);
        Assert.Equal(finish ? 1 : 2, (await h.Store.ListFeedbackAsync(run.Id)).Count(f => f.Feedback.Reason == ReviewCheck.UnfinishedHandoffReason));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage is "implement-repair" or "handoff-correction" or "replan");
        Assert.Equal(finish ? 1 : 0, h.Workspaces.CommitMessages.Count);
    }

    [Fact]
    public async Task Unfinished_candidate_and_review_survive_reopening_the_store()
    {
        await using var h = new TaskRecoveryHarness(maxReplans: 1, maxVerifyRepairs: 2);
        var original = h.Runner.Handler!;
        string? blocker = null;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var answer = await original(call, index, ct);
            if (call.Request.Role != "implement" || !call.Request.Prompt.Contains("<task_review_checklist>")) return answer;
            using var checklist = JsonDocument.Parse(call.Request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
            blocker = Assert.Single(checklist.RootElement.EnumerateArray()).GetProperty("id").GetString();
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] {
                new { id = blocker, status = "unfinished", justification = "Add the missing edge assertion" }
            } }) };
        };
        var run = await h.FailAsync();
        Assert.NotNull(blocker);
        await h.ReopenAsync();
        var source = (await h.RequestAsync(run)).Source;
        var checkpoint = await ((ITaskRecoveryStore)h.Store).GetTaskCheckpointAsync(run.Id, source.Plan, source.TaskNumber, source.ExecutionId);
        Assert.NotNull(checkpoint);
        Assert.Equal(ReviewCheck.UnfinishedHandoffReason, checkpoint.FailureKind);
        var unfinished = Assert.Single(await h.Store.ListFeedbackAsync(run.Id, "implement", source.TaskNumber),
            f => f.Feedback.Reason == ReviewCheck.UnfinishedHandoffReason).Feedback;
        Assert.Equal(blocker, Assert.Single(unfinished.UnfinishedIds!));
        Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(checkpoint.Workspace.WorktreePath, "seed.txt")));
        var prompt = await TaskRecoveryPlan.HandoffPromptAsync(h.Store, new(checkpoint, null));
        Assert.Contains("Add the missing edge assertion", prompt);
        Assert.Contains(blocker, prompt.Split("outstandingBlockers")[1]);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Single(h.Workspaces.Commits); // Only the earlier accepted task.
    }

    [Fact]
    public async Task Compiler_then_assertion_then_two_review_blockers_converge_without_replanning()
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: 2, maxVerifyRepairs: 2, maxReplans: 1, pi: new() { DefaultModel = "model" });
        h.Workspaces.Snapshots = ["initial", "compiler-fix", "assertion-fix", "review-fix"];
        const string compiler = "Cart.cs(17,9): error CS0103: The name 'discountTotal' does not exist in the current context";
        const string assertion = "Assert.Equal() Failure: Expected: 17 Actual: 19";
        h.Commands.On(Build, FakeCommand.Fail(1, compiler), FakeCommand.Pass());
        h.Commands.On(Test, FakeCommand.Fail(1, assertion), FakeCommand.Pass());
        var commandsAtDispatch = new List<int>();
        h.Runner.Handler = async (_, index, _) =>
        {
            commandsAtDispatch.Add(h.Commands.Requests.Count);
            Assert.Empty(h.Workspaces.CommitMessages);
            if (index < 3) return Ok;
            if (index == 3) return Reject with { FinalText = $$"""{"summary":"two","findings":[{{SavedValueBlocker}},{"severity":"must","problem":"missing discount assertion","origin":"regression","regression":{"trigger":"Save a discount","failure":"Reload loses discount"} }]}""" };
            if (index == 4)
            {
                var review = Assert.Single(await Reviews(h.Store, 1));
                return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] { 1, 2 }.Select(i => new
                {
                    id = $"R{review.Id}-B{i}", status = "addressed", change = "Persisted value and discount",
                    reference = "Reload asserts the stored total and discount"
                }) }) };
            }
            Assert.Equal(5, index);
            return Approve;
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var requests = h.Runner.Requests;
        Assert.Equal(["implement", "implement", "implement", "review", "implement", "review"], requests.Select(r => r.Role));
        Assert.Equal([0, 1, 3, 5, 5, 7], commandsAtDispatch);
        Assert.Equal([Build, Build, Test, Build, Test, Build, Test], h.Commands.CommandLines);
        Assert.Contains(compiler, requests[1].Prompt.Replace("\\u0027", "'"));
        Assert.Contains(assertion, requests[2].Prompt);
        var reviewRepair = requests[4].Prompt;
        using var rows = JsonDocument.Parse(reviewRepair.Split("<previous_attempts>")[1].Split("</previous_attempts>")[0]);
        Assert.Equal(ReviewFeedback.Reason, Assert.Single(rows.RootElement.EnumerateArray()).GetProperty("reason").GetString());
        Assert.DoesNotContain("CS0103", reviewRepair);
        Assert.DoesNotContain(assertion, reviewRepair);
        Assert.Equal(3, (await h.Store.ListFeedbackAsync(run.Id)).Count);
        Assert.All(requests.Where(r => r.Role == "review"), r => Assert.Equal(ToolProfile.WorktreeRead, r.Tools));
        var reviews = await Reviews(h.Store, run.Id);
        Assert.Equal(2, reviews.Count);
        using var checklist = JsonDocument.Parse(requests[4].Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        Assert.Equal([$"R{reviews[0].Id}-B1", $"R{reviews[0].Id}-B2"],
            checklist.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
        Assert.Equal(2, (await Implements(h.Store, run.Id)).Count);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Single(h.Workspaces.CommitMessages);
    }
}
