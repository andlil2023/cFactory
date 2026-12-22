using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    private static string BoundedScopePlan(int criteriaPerTask)
    {
        var criteria = Enumerable.Range(1, 12).Select(i => new
        {
            id = $"AC{i}", text = $"Synthetic observable outcome {i}", check = "review",
            how = "Inspect the corresponding synthetic boundary.",
            verification = new { risk = "Boundary compatibility", existingEvidence = "unknown", gaps = "Review boundary",
                level = "review", ownership = $"Boundary {(i - 1) / criteriaPerTask + 1}" }
        }).ToArray();
        var tasks = criteria.Chunk(criteriaPerTask).Select((group, i) => new
        {
            title = $"Boundary {i + 1}",
            description = "These related outcomes form one coherent boundary; inspect its complete behavior and compatibility together.",
            criteria = group.Select(c => c.id).ToArray(), areas = Array.Empty<string>()
        });
        return JsonSerializer.Serialize(new { summary = "Synthetic boundary plan", criteria, tasks, gaps = Array.Empty<object>() });
    }

    [Theory]
    [InlineData(3, 4)]
    [InlineData(4, 3)]
    public async Task Delivered_scope_guidance_preserves_large_issue_coverage_and_a_soft_task_target(int criteriaPerTask, int taskCount)
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, maxAcceptanceCriteria: 12);
        var finalVerdict = JsonSerializer.Serialize(new { approved = true, summary = "Synthetic review", findings = Array.Empty<object>(),
            criteria = Enumerable.Range(1, 12).Select(i => new { id = $"AC{i}", met = true, reason = "Synthetic evidence" }) });
        Answer(h, Ok with { FinalText = BoundedScopePlan(criteriaPerTask) }, (call, _, _) => Task.FromResult(call.Request.Role != "review"
            ? Ok : IsFinalReview(call.Request) ? FinalApprove with { FinalText = finalVerdict } : Approve));
        var run = await h.Scheduler.SubmitAsync("synthetic:scope", "Bounded tasks", "Twelve synthetic boundary outcomes.", "r", h.RepoPath);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var prompt = RequestsOf(h, "investigate").First().Prompt;
        Assert.Contains("Target one to three acceptance criteria per implementation task", prompt);
        Assert.Contains("soft planning target, not a hard limit or a quota", prompt);
        Assert.Contains("one completion/proof owner by exact task title", prompt);
        Assert.Contains("at most 12 acceptance criteria", prompt);
        Assert.DoesNotContain("for a large PBI make the tasks larger", prompt);
        var spec = (await h.Store.GetSpecificationAsync(run.Id))!;
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(12, spec.Criteria.Count);
        Assert.Equal(taskCount, tasks.Count);
        Assert.All(tasks, task => Assert.Equal(criteriaPerTask, task.Criteria.Count));
        Assert.Equal(spec.Criteria.Select(c => c.Id).Order(), tasks.SelectMany(t => t.Criteria).Order());
        foreach (var criterion in spec.Criteria)
            Assert.Contains(tasks, task => task.Title == criterion.Verification!.Ownership && task.Criteria.Contains(criterion.Id));
        var finalPrompt = RequestsOf(h, "review").Last().Prompt;
        foreach (var criterion in spec.Criteria) Assert.Contains(criterion.Id, finalPrompt);
    }
}
