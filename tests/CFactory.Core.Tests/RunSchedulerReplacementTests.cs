using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

public partial class RunSchedulerTests
{
    [Theory]
    [InlineData("complete", true)]
    [InlineData("missing-only", false)]
    [InlineData("duplicate", false)]
    [InlineData("foreign", false)]
    public async Task Correction_requires_a_self_contained_two_item_replacement(string mode, bool accepted)
    {
        await using var h = new Harness(review: true, investigate: false, verify: BuildAndTest, maxAttempts: 3);
        h.Workspaces.Snapshots = ["A", "B"];
        string? first = null, second = null;
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject with { FinalText = $$"""{"summary":"two","findings":[{{SavedValueBlocker}},{"severity":"must","problem":"missing assertion","origin":"regression","regression":{"trigger":"Save a discount","failure":"Reload loses discount"} }]}""" };
            if (index == 2)
            {
                var id = (await Reviews(h.Store, 1)).Single().Id;
                first = $"R{id}-B1";
                second = $"R{id}-B2";
                return Ok with { FinalText = Claim(first) };
            }
            if (index != 3) return Approve;
            Assert.Contains(await h.Store.ListFeedbackAsync(1), f => f.Feedback.Reason == ReviewCheck.CorrectionRequested);
            string?[] ids = mode switch
            {
                "complete" => [first, second], "missing-only" => [second],
                "duplicate" => [first, first, second], _ => [first, "R9999-B2"]
            };
            return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = ids.Select(id => new
                { id, status = "addressed", change = "Persisted value", reference = "Reload asserts the stored total" }) }) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, accepted ? RunState.Succeeded : RunState.Failed);
        var request = h.Runner.Requests[3];
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Null(request.RunQuickCheck);
        Assert.Empty(request.AllowedCommands);
        Assert.Contains($"Complete required ID set: [\"{first}\",\"{second}\"]", request.Prompt);
        Assert.Contains("including still-valid entries", request.Prompt);
        Assert.Contains("nothing is merged", request.Prompt);
        Assert.Contains("read-only correction cannot complete missing edits", request.Prompt);
        Assert.Contains("untrusted claims", request.Prompt);
        using var prior = JsonDocument.Parse(request.Prompt.Split("<prior_response>")[1].Split("</prior_response>")[0]);
        Assert.Equal(first, prior.RootElement.GetProperty("validEntries")[0].GetProperty("id").GetString());
        Assert.Contains(second!, prior.RootElement.GetProperty("diagnostics")[0].GetString());
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "handoff-correction");
        Assert.Equal(accepted ? 2 : 1, (await Reviews(h.Store, run.Id)).Count);
        Assert.Equal(accepted ? 2 : 1, h.Commands.Requests.Count(r => r.Args.Contains("build")));
        if (!accepted) Assert.Equal(ReviewCheck.CorrectionExhausted, (await h.Store.ListFeedbackAsync(run.Id)).Last().Feedback.Reason);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("existing")]
    [InlineData("dispute")]
    public async Task Review_not_disposition_wording_decides_whether_the_assertion_exists(string scenario)
    {
        await using var h = new Harness(review: true, investigate: false, maxAttempts: 2, maxReplans: 0);
        h.Workspaces.Snapshots = ["before", "after"];
        string? id = null;
        h.Runner.Handler = async (call, index, _) =>
        {
            if (index == 0) return Ok;
            if (index == 1) return Reject;
            if (index == 2)
            {
                id = $"R{(await Reviews(h.Store, 1)).Single().Id}-B1";
                object entry = scenario == "dispute" ? new { id, status = "disputed", justification = "ReloadTest already asserts the one-item total required by the rule" }
                    : new { id, status = "addressed", change = scenario == "missing" ? "Reload assertion not yet added" : "Existing test covers reload", reference = "ReloadTest.cs:15" };
                return Ok with { FinalText = JsonSerializer.Serialize(new { dispositions = new[] { entry } }) };
            }
            return scenario != "missing" ? Approve : Reject with { FinalText = JsonSerializer.Serialize(new
            {
                summary = "incomplete", findings = new[] { new { severity = "must", problem = "Missing observation: saved total after reload",
                    fix = "Assert the persisted total after reopening", origin = "unresolved", priorBlockerId = id, unresolved = TestRegression(1) } }
            }) };
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, scenario == "missing" ? RunState.Failed : RunState.Succeeded);
        Assert.Contains("Never label unfinished work as addressed", h.Runner.Requests[2].Prompt);
        Assert.Contains("invent an external impediment", h.Runner.Requests[2].Prompt);
        Assert.Contains("concrete counterevidence", h.Runner.Requests[2].Prompt);
        var reviewer = h.Runner.Requests[3];
        Assert.Equal("review", reviewer.Role);
        Assert.Contains("Do not decide from wording alone", reviewer.Prompt);
        Assert.Contains(id!, reviewer.Prompt);
        Assert.Equal(2, (await Reviews(h.Store, run.Id)).Count);
        if (scenario == "missing")
        {
            var last = (await h.Store.ListFeedbackAsync(run.Id)).Last().Feedback;
            Assert.Equal(ReviewFeedback.Reason, last.Reason);
            Assert.Contains(id!, last.Details);
            Assert.Contains("Missing observation", last.Details);
            Assert.Contains("Assert the persisted total", last.Details);
            Assert.DoesNotContain("commit", h.Workspaces.Calls);
        }
    }
}
