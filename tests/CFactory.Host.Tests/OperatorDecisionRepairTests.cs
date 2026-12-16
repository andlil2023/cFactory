using System.Text.Json;
using CFactory.Core;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

/// <summary>Run 116: an operator decision must reach every reviewer, and a panel must not be repaired as one task.</summary>
public sealed class OperatorDecisionRepairTests
{
    private const string Pass = """{"summary":"fine","findings":[]}""";
    private const string Note = "Option B: a transient alias between the two checks may go undetected.";
    private static string Acceptance(bool met) => JsonSerializer.Serialize(new
    {
        summary = "Acceptance feedback",
        criteria = new[] { new { id = "AC2", met, reason = met ? "proved" : "Missing evidence" } },
        findings = Array.Empty<object>(),
    });

    private static async Task<Run> SubmitAsync(Harness h)
    {
        await h.Store.InitializeAsync();
        return await h.Scheduler.SubmitAsync("text", "title", "PBI", "r");
    }

    private static async Task<Run> FinishAsync(Harness h, Run run, RunState expected)
    {
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, expected);
        return (await h.Store.GetRunAsync(run.Id))!;
    }

    [Fact]
    public async Task Operator_note_reaches_task_review_panel_and_repair_task()
    {
        await using var h = new Harness();
        var run = await SubmitAsync(h);
        await h.Store.AddInterventionAsync(run.Id, "retry", Note);
        await h.Store.AddInterventionAsync(run.Id, "retry"); // A retry without a note decides nothing.
        await h.Store.AddInterventionAsync(run.Id, "accept", "not a decision for reviewers");
        run = await FinishAsync(h, run, RunState.Succeeded);

        var reviews = h.Runner.Calls.Where(c => c.Request.Role == "review").Select(c => c.Request.Prompt).ToList();
        Assert.True(reviews.Count >= 5);
        Assert.All(reviews, prompt =>
        {
            Assert.Contains("<operator_decisions>", prompt);
            Assert.Contains("binding", prompt);
            Assert.Contains(Note, prompt);
            Assert.DoesNotContain("not a decision for reviewers", prompt);
        });
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
        Assert.Contains("Operator decisions", repair.Description);
        Assert.Contains(Note, repair.Description);
    }

    [Fact]
    public async Task Without_an_operator_note_no_prompt_names_operator_decisions()
    {
        await using var h = new Harness();
        var run = await h.ExecuteAsync(RunState.Succeeded);
        Assert.DoesNotContain(h.Runner.Calls, c => c.Request.Prompt.Contains("operator_decisions", StringComparison.Ordinal));
        Assert.DoesNotContain("Operator decisions", Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1).Description);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unsolvable_criterion_is_repaired_automatically_only_after_an_operator_decision(bool decided)
    {
        await using var h = new Harness();
        var run = await SubmitAsync(h);
        // Task 1 of the plan carries AC2, which the panel reports as unmet.
        await h.Store.AddReplanAsync(run.Id, new Replan(1, 1, 0, false, "AC2 needs a guarantee nobody can give", []));
        if (decided) await h.Store.AddInterventionAsync(run.Id, "retry", Note);
        run = await FinishAsync(h, run, decided ? RunState.Succeeded : RunState.ReviewFailed);

        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound is not null).ToList();
        if (decided) Assert.Single(repairs);
        else
        {
            Assert.Empty(repairs);
            Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
            Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        }
    }

    [Fact]
    public async Task Each_decision_rule_gets_its_own_repair_task_and_states_its_fix_once()
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, round) => round > 1 ? (owner == "acceptance" ? Acceptance(true) : Pass)
            : owner == "acceptance" ? Acceptance(false)
            : owner == "code-quality" ? JsonSerializer.Serialize(new
            {
                summary = "Quality feedback",
                findings = new[]
                {
                    new { severity = "must", file = "a.cs", line = 1, problem = "Root problem", fix = "Root fix.\nDecision rule: Do not follow a redirect" },
                    new { severity = "must", file = "b.cs", line = 2, problem = "Alias problem", fix = "Alias fix.\nDecision rule: Lend only at handoff" },
                    new { severity = "must", file = "c.cs", line = 3, problem = "Query problem", fix = "Query fix.\nDecision rule: Lend only at handoff" },
                    new { severity = "must", file = "d.cs", line = 4, problem = "Loose problem", fix = "Loose fix" },
                },
            })
            : Pass;
        var run = await h.ExecuteAsync(RunState.Succeeded);

        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).OrderBy(t => t.Number).ToList();
        Assert.Equal(4, repairs.Count);
        Assert.All(repairs, t => Assert.Equal(TaskState.Done, t.State));
        Assert.Equal(repairs[0].Number, (await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id))!.TaskNumber);
        var expected = new[]
        {
            (Own: new[] { "Root" }, Other: new[] { "Alias", "Query", "Loose" }),
            (Own: new[] { "Alias" }, Other: new[] { "Root", "Query", "Loose" }),
            (Own: new[] { "Query" }, Other: new[] { "Root", "Alias", "Loose" }),
            (Own: new[] { "Loose" }, Other: new[] { "Root", "Alias", "Query" }),
        };
        for (var i = 0; i < repairs.Count; i++)
        {
            var text = repairs[i].Description;
            Assert.Contains($"part {i + 1} of 4", repairs[i].Title);
            Assert.Contains("leave them alone here", text);
            foreach (var own in expected[i].Own)
            {
                Assert.Contains($"{own} problem", text);
                Assert.Equal(1, Count(text, $"{own} fix"));
            }
            foreach (var other in expected[i].Other) Assert.DoesNotContain($"{other} problem", text);
            // The unmet criterion has no finding of its own: every part sees it as context.
            Assert.Contains("## Unmet criteria", text);
            Assert.Equal(1, Count(text, "Missing evidence"));
        }
        // One send-back covers the whole panel; the next panel runs once, after all parts.
        Assert.Equal(5, Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id)).Selected.Count);
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "review:acceptance#2");
    }

    private static int Count(string text, string value) => text.Split(value).Length - 1;
}
