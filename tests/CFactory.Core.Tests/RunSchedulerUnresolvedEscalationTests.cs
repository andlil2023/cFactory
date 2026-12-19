using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Fact]
    public async Task Confirmed_unresolved_review_escalates_before_two_unfinished_attempts_and_keeps_all_gates()
    {
        var pi = new PiConfig { DefaultModel = "base", Models = new() { [FactoryConfig.ImplementEscalationKey] = "strong" } };
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 4, maxReplans: 0, pi: pi);
        h.Workspaces.Snapshots = ["initial", "second", "fixed"];
        string? first = null;
        h.Runner.Handler = async (_, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 2)
            {
                first = $"R{Assert.Single(await Reviews(h.Store, 1)).Id}-B1";
                return Ok with { FinalText = Claim(first) };
            }
            if (index == 3) return Reject with { FinalText = JsonSerializer.Serialize(new
            {
                summary = "incomplete", findings = new[] { new { severity = "must", problem = "Missing observation: saved total after reload",
                    fix = "Assert the persisted total after reopening", origin = "unresolved", priorBlockerId = first, unresolved = TestRegression(1) } }
            }) };
            if (index == 6) return Approve;
            var id = $"R{(await Reviews(h.Store, 1)).Last().Id}-B1";
            return Ok with { FinalText = index == 4 ? JsonSerializer.Serialize(new { dispositions = new[] {
                new { id, status = "unfinished", justification = "Still need a reload assertion" }
            } }) : Claim(id) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(["base", "base", "base", "base", "strong", "strong", "base"], h.Runner.Requests.Select(r => r.Model));
        var writers = await Implements(h.Store, run.Id);
        Assert.Equal(["base", "base", "strong", "strong"], writers.Select(e => e.Model));
        Assert.Contains(await h.Store.ListOutputAsync(writers[2].Id), o => o.Text.Contains("independent review confirmed"));
        Assert.Equal(6, h.Commands.Requests.Count);
        Assert.Single(h.Workspaces.CommitMessages);
    }

    [Fact]
    public void Confirmed_recurrence_requires_a_current_task_local_link_and_matching_durable_history()
    {
        var must = new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing proof", null);
        var first = new Review(1, 21, false, "reject", [], [must], Task: 1);
        var linked = must with { Origin = "unresolved", Recheck = new("R21-B1", "Save", "Reload loses the value") };
        var next = new Review(2, 22, false, "reject", [], [linked], Task: 1);
        var a = AttemptFeedback.Create(1, ReviewFeedback.Source, ReviewFeedback.Reason, "", "", []) with { ReviewExecutionId = 21 };
        var b = a with { Attempt = 2, ReviewExecutionId = 22 };
        string? Match(Review prior, Review current) => TaskReviewHandoff.ConfirmedUnresolved(1, 3, [a,b], [prior,current]);
        Assert.Equal("R22-B1", Match(first, next));
        Assert.Null(Match(first with { Task = 2 }, next));
        Assert.Null(Match(first with { Approved = true }, next));
        Assert.Null(Match(first, next with { Round = 1 }));
        Assert.Null(Match(first, next with { Findings = [linked with { Origin = "regression" }] }));
        Assert.Null(Match(first, next with { Findings = [linked with { Recheck = null }] }));
        Assert.Null(Match(first, next with { Findings = [linked with { Recheck = new("R21-B2", "Save", "Fail") }] }));
        Assert.Null(Match(first, next with { Findings = [linked with { Severity = RuleSeverity.Should }] }));
        var unfinished = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.UnfinishedHandoffReason, "", "", [])
            with { UnfinishedIds = ["R21-B1"], ReviewExecutionId = 21 };
        Assert.Equal("R22-B1", TaskReviewHandoff.ConfirmedUnresolved(1, 4, [a,unfinished,b with { Attempt = 3 }], [first,next with { Attempt = 3 }]));
        Assert.Null(TaskReviewHandoff.ConfirmedUnresolved(1, 4, [a,b,unfinished with { Attempt = 3 }], [first,next]));
    }

    [Fact]
    public async Task Resume_model_is_validated_persisted_and_limited_to_the_replacement_writer()
    {
        await using var h = new TaskRecoveryHarness();
        h.Config.Models["implement"] = "base";
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        var failed = await h.FailAsync();
        var resume = (await h.RequestAsync(failed)) with { Model = "strong" };
        await h.ReopenAsync();
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, resume with { Model = "unknown" }));
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, resume with { Mode = TaskRecoveryMode.Clean }));
        await h.Scheduler.RetryAsync(failed.Id, null, resume);
        await h.ReopenAsync();
        var count = h.Runner.Requests.Count;
        int edits = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement")
            {
                File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, $"repair-{++edits}.txt"), "done");
                return Task.FromResult(Ok);
            }
            return Task.FromResult(call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
                ? new AgentResult(true, null, 1, 1, """{"summary":"accepted","criteria":[{"id":"AC1","met":true,"reason":"proof"}],"findings":[]}""") : Approve);
        };
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Succeeded);
        var requests = h.Runner.Requests.Skip(count).ToArray();
        Assert.Equal(["strong", "base"], requests.Where(r => r.Role == "implement").Select(r => r.Model));
        Assert.DoesNotContain(requests, r => r.Role != "implement" && r.Model == "strong");
        var writer = Assert.Single(await h.Store.ListExecutionsAsync(failed.Id), e => e.Model == "strong");
        Assert.Contains(await h.Store.ListOutputAsync(writer.Id), o => o.Text.Contains("operator selected strong"));
    }
}
