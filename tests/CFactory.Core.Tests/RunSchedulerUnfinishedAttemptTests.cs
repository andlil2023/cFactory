using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData(4)]
    [InlineData(3)]
    public async Task Unfinished_outer_attempts_still_escalate_after_an_inner_verification_failure(int budget)
    {
        var pi = new PiConfig { DefaultModel = "base", Models = new() { [FactoryConfig.ImplementEscalationKey] = "strong" } };
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest,
            maxAttempts: budget, maxVerifyRepairs: 1, maxReplans: 2, pi: pi);
        h.Commands.On(Test, FakeCommand.Pass(), FakeCommand.Fail(1, "Assert.Contains() failed"), FakeCommand.Pass());
        string? blocker = null;
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            blocker ??= $"R{Assert.Single(await Reviews(h.Store, 1)).Id}-B1";
            if (index == 3 || index == 5) return Ok with { FinalText = Claim(blocker) };
            if (index == 6) return Approve;
            Assert.Contains(index, new[] { 2, 4 });
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] {
                new { id = blocker, status = "unfinished", justification = "Still need a host-owned root policy and its boundary test" }
            } }) };
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, budget == 4 ? RunState.Succeeded : RunState.Failed);

        var writers = await Implements(h.Store, run.Id);
        Assert.Equal(Enumerable.Range(1, budget), writers.Select(e => e.Attempt));
        Assert.Equal(budget == 4 ? ["base", "base", "base", "strong"] : new[] { "base", "base", "base" }, writers.Select(e => e.Model));
        Assert.Equal(budget == 4 ? ["base", "base", "base", "base", "base", "strong", "base"] : new[] { "base", "base", "base", "base", "base" }, h.Runner.Requests.Select(r => r.Model));
        var repair = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "implement-repair");
        Assert.Equal(3, repair.Attempt);
        Assert.Equal("base", repair.Model);
        var feedback = (await h.Store.ListFeedbackAsync(run.Id)).Select(f => f.Feedback).ToArray();
        Assert.Equal([1, 2, 3, 3], feedback.Select(f => f.Attempt));
        Assert.Equal([ReviewFeedback.Reason, ReviewCheck.UnfinishedHandoffReason, "exit-code", ReviewCheck.UnfinishedHandoffReason], feedback.Select(f => f.Reason));
        Assert.NotEmpty(feedback[2].FactoryVerification!);
        Assert.NotNull(blocker);
        Assert.Equal([blocker], feedback[3].UnfinishedIds);
        if (budget == 4)
        {
            Assert.Contains(await h.Store.ListOutputAsync(writers[3].Id), o => o.Text.Contains($"{blocker} remained unfinished in attempts 2 and 3"));
            Assert.Contains(blocker, h.Runner.Requests[5].Prompt);
            Assert.Single(h.Workspaces.CommitMessages);
        }
        else Assert.Empty(h.Workspaces.CommitMessages);
        Assert.Equal(budget == 4 ? 6 : 4, h.Commands.Requests.Count);
        Assert.Equal(budget == 4 ? 2 : 1, (await Reviews(h.Store, run.Id)).Count);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain("reset", h.Workspaces.Calls);
    }

    [Fact]
    public void Recurrence_uses_terminal_outer_handoffs_without_hiding_unrecovered_or_unknown_failures()
    {
        var finding = new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing root policy", "Observe the real boundary");
        var review = new Review(1, 12, false, "reject", [], [finding], Task: 1);
        var rejected = ReviewFeedback.Create(1, new("reject", [finding]), [], 12);
        var first = AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.UnfinishedHandoffReason, "", "", [])
            with { ReviewExecutionId = 12, UnfinishedIds = ["R12-B1"] };
        var next = first with { Attempt = 3 };
        var check = AttemptFeedback.Create(3, "tests", "exit-code", "bad", "", []) with
        {
            FactoryVerification = [new("tests", false, 1, TimeSpan.Zero)],
            Routing = new(VerificationRoute.Candidate, "tests", false)
        };
        string? Match(params AttemptFeedback[] history) => TaskReviewHandoff.RecurringUnfinished(1, 4,
            history.Select(f => AttemptFeedback.FromJson(f.ToJson())).ToArray(), [review]);

        Assert.Equal("R12-B1", Match(rejected, first, check, next));
        Assert.Equal("R12-B1", Match(rejected, check with { Attempt = 2 }, first, check, next));
        Assert.Equal("R12-B1", Match(rejected, first, check, check with { Reason = "timeout" }, next));
        Assert.Null(Match(rejected, first, next, check)); // No terminal handoff after this failure.
        Assert.Null(Match(rejected, first, check));
        Assert.Null(Match(rejected, first, check with { Attempt = 2 }, next)); // Out-of-order attempt history.
        Assert.Null(Match(rejected, first, check with { FactoryVerification = null }, next));
        Assert.Null(Match(rejected, first, check with { FactoryVerification = [] }, next));
        Assert.Null(Match(rejected, first, check with { Source = "provider", Reason = "provider-error" }, next));
        Assert.Null(Match(rejected, first, rejected with { Attempt = 3 }, next));
        Assert.Null(Match(rejected, first, check with { Reason = ReviewCheck.CorrectionExhausted }, next));
        Assert.Null(Match(rejected, first, next, next with { Attempt = 4 }));
        Assert.Null(Match(rejected, first, check with { FactoryVerification = [new("other", false, 1, TimeSpan.Zero)] }, next));
        Assert.Null(Match(rejected, first, check with { FactoryVerification = [new("tests", true, 0, TimeSpan.Zero)] }, next));
        Assert.Null(Match(rejected, first, check with { Routing = new(VerificationRoute.Candidate, "tests", true) }, next));
        Assert.Null(Match(rejected, first, next with { ReviewExecutionId = 99 }));
        Assert.Null(Match(rejected, first, next with { UnfinishedIds = ["R12-B2"] }));
        Assert.Null(Match(rejected, first, next with { Attempt = 4 }));
    }
}
