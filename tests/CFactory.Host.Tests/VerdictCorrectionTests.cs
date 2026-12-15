using CFactory.Core;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class VerdictCorrectionTests
{
    private static AgentResult Answer(string text) => new(true, null, 0, 0, text);
    private const string Invalid = """{"findings":[{"severity":"must","criterion":"AC2","problem":"No fixed reference"}]}""";
    private const string Corrected = """
        {"corrections":[{"id":"F1","status":"corrected","criterionEvidence":{"kind":"test-gap","trigger":"Remove reminder","failure":"Equality still passes","inspection":{"result":"gap-found","inspectedTests":["Compare"],"missing":"fixed reference"}}}]}
        """;

    [Fact]
    public async Task Run25_shape_is_normalized_and_rejected_without_correction_and_remains_visible_after_reopen()
    {
        await using var h = new Harness(enabled: false, maxReplans: 0);
        var fallback = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => call.Request.Role != "review" ? fallback(call, index, ct) : Task.FromResult(Answer("""
            {"summary":"Task blocked","findings":[{"severity":"must","problem":"Two captures are not a reference","criterion":"AC2",
            "criterionEvidence":{"kind":"test-gap","trigger":"Remove the reminder","failure":"Both captures still match"},
            "inspection":{"result":"gap-found","inspectedTests":["Compare"],"missing":"Fixed reference"}}]}
            """));
        var run = await h.ExecuteAsync(RunState.Failed);
        await h.ReopenAsync();
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.False(review.Approved);
        Assert.Equal("Fixed reference", Assert.Single(review.Findings).CriterionEvidence!.Inspection!.Missing);
        Assert.Single(h.Runner.Requests, r => r.Role == "review");
        var detail = await new DtoMapper().BuildDetailAsync(h.Store, run.Id);
        var audit = Assert.Single(detail!.VerdictAudits);
        Assert.Equal(review.ExecutionId, audit.ReviewExecutionId);
        Assert.Null(audit.CorrectionExecutionId);
        var decision = Assert.Single(audit.Decisions);
        Assert.Equal(("must", "normalized", "must"), (decision.OriginalSeverity, decision.Action, decision.EffectiveSeverity));
        Assert.Contains("Both captures still match", decision.Original);
        Assert.Empty(h.Workspaces.CommitMessages);
    }

    [Fact]
    public async Task Unreadable_retry_and_targeted_correction_have_separate_budgets_and_one_authoritative_review()
    {
        await using var h = new Harness(enabled: false, maxReplans: 0);
        var fallback = h.Runner.Handler!;
        var calls = 0;
        h.Runner.Handler = (call, index, ct) => call.Request.Role != "review" ? fallback(call, index, ct)
            : Task.FromResult(Answer(++calls switch { 1 => "not JSON", 2 => Invalid, _ => Corrected }));
        var run = await h.ExecuteAsync(RunState.Failed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var steps = executions.Where(e => e.Role == "review").ToArray();
        Assert.Equal(["review", "review", "review-verdict-correction"], steps.Select(e => e.Stage));
        Assert.Single(executions, e => e.Stage == "implement");
        var request = h.Runner.Requests.Last();
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Empty(request.AllowedCommands);
        Assert.Contains("No fixed reference", request.Prompt);
        Assert.Contains("Repair is verified", request.Prompt);
        Assert.DoesNotContain("<diff>", request.Prompt);
        await h.ReopenAsync();
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.Equal(steps[1].Id, review.ExecutionId);
        Assert.False(review.Approved);
        Assert.Equal("fixed reference", Assert.Single(review.Findings).CriterionEvidence!.Inspection!.Missing);
        var audit = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id));
        Assert.Equal(steps[2].Id, audit.CorrectionExecutionId);
        Assert.Equal("corrected", Assert.Single(audit.Decisions).Action);
        Assert.Equal(Invalid, audit.OriginalResponse);
        Assert.Equal(Corrected, audit.CorrectionResponse);
        Assert.False(await h.Store.TryRecordVerdictAsync(run.Id, audit with { Status = "pending" }));
        Assert.Equal(review.ExecutionId, Assert.Single(await h.Store.ListFeedbackAsync(run.Id)).Feedback.ReviewExecutionId);
    }

    [Fact]
    public async Task Correction_is_one_batch_and_cannot_disturb_other_findings()
    {
        await using var h = new Harness(enabled: false, maxReplans: 0);
        var fallback = h.Runner.Handler!;
        const string mixed = """
            {"findings":[{"severity":"should","problem":"untouched advice"},{"severity":"must","problem":"first bad"},
            {"severity":"must","criterion":"AC2","problem":"valid blocker","criterionEvidence":{"kind":"defect","trigger":"save","failure":"lost"}},
            {"severity":"must","problem":"second bad"}]}
            """;
        const string answer = """
            {"corrections":[{"id":"F4","status":"downgraded","justification":"Style only"},
              {"id":"F2","status":"withdrawn","justification":"Existing test covers this"}]}
            """;
        h.Runner.Handler = (call, index, ct) => call.Request.Role != "review" ? fallback(call, index, ct)
            : Task.FromResult(Answer(call.Request.Prompt.Contains("<correction_data>") ? answer : mixed));
        var run = await h.ExecuteAsync(RunState.Failed);
        var request = Assert.Single(h.Runner.Requests, r => r.Prompt.Contains("<correction_data>"));
        Assert.DoesNotContain("untouched advice", request.Prompt);
        Assert.DoesNotContain("valid blocker", request.Prompt);
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.Equal(["untouched advice", "valid blocker", "second bad"], review.Findings.Select(f => f.Problem));
        Assert.Equal([RuleSeverity.Should, RuleSeverity.Must, RuleSeverity.Should], review.Findings.Select(f => f.Severity));
        var decisions = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id)).Decisions;
        Assert.Equal(["withdrawn", "downgraded"], decisions.Select(d => d.Action));
        Assert.Equal("Style only", decisions[1].Justification);
        Assert.Null(decisions[0].EffectiveSeverity);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("""{"corrections":[{"id":"F1","status":"corrected","status":"withdrawn","justification":"no"}]}""")]
    [InlineData("""{"corrections":[]}""")]
    [InlineData("""{"corrections":[{"id":"F1","status":"withdrawn","justification":" "}]}""")]
    [InlineData("""{"corrections":[{"id":"F1","status":"downgraded","justification":"x"},{"id":"F1","status":"withdrawn","justification":"y"}]}""")]
    [InlineData("""{"corrections":[{"id":"F2","status":"withdrawn","justification":"x"}]}""")]
    [InlineData("""{"corrections":[{"id":"F1","status":"corrected","problem":"substitute","criterionEvidence":{"kind":"defect","trigger":"save","failure":"lost"}}]}""")]
    [InlineData("""{"corrections":[{"id":"F1","status":"corrected","criterionEvidence":{"kind":"test-gap","trigger":"save","failure":"lost"}}]}""")]
    public async Task Bad_correction_fails_without_approval_commit_replan_or_new_implementation(string response)
    {
        await using var h = new Harness(enabled: false, maxAttempts: 3);
        var fallback = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => call.Request.Role != "review" ? fallback(call, index, ct)
            : Task.FromResult(Answer(call.Request.Prompt.Contains("<correction_data>") ? response : Invalid));
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Contains("review-verdict-correction-exhausted", run.FailureReason);
        Assert.Single(h.Runner.Requests, r => r.Role == "implement");
        Assert.Equal(2, h.Runner.Requests.Count(r => r.Role == "review"));
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.Empty(h.Workspaces.CommitMessages);
        await h.ReopenAsync();
        var audit = Assert.Single((await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.VerdictAudits);
        Assert.Equal("failed", audit.Status);
        Assert.NotNull(audit.Error);
        Assert.Equal(response, audit.CorrectionResponse);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Repair_correction_rechecks_current_evidence_against_the_same_blocker(bool valid)
    {
        await using var h = new Harness(enabled: false, maxAttempts: 2, maxReplans: 0);
        var fallback = h.Runner.Handler!;
        string? blocker = null;
        h.Runner.Handler = (call, index, ct) =>
        {
            var prompt = call.Request.Prompt;
            if (prompt.Contains("<task_review_checklist>"))
            {
                var checklist = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
                    prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
                blocker = checklist[0].GetProperty("id").GetString();
                return Task.FromResult(Answer($$"""
                    {"dispositions":[{"id":"{{blocker}}","status":"addressed","change":"Add check","reference":"SaveTests"}]}
                    """));
            }
            if (call.Request.Role != "review") return fallback(call, index, ct);
            if (prompt.Contains("<correction_data>"))
                return Task.FromResult(Answer(valid ? Corrected :
                    """{"corrections":[{"id":"F1","status":"corrected","priorBlockerId":"R999-B1"}]}"""));
            if (blocker is null) return Task.FromResult(Answer("""
                {"findings":[{"severity":"must","criterion":"AC2","problem":"No fixed reference",
                  "criterionEvidence":{"kind":"defect","trigger":"edit reminder","failure":"undetected"}}]}
                """));
            return Task.FromResult(Answer($$$"""
                {"findings":[{"severity":"must","criterion":"AC2","problem":"Gap remains","origin":"unresolved",
                  "priorBlockerId":"{{{blocker}}}","unresolved":{"trigger":"remove reminder","failure":"still passes"}}]}
                """));
        };
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.NotNull(blocker);
        var correction = Assert.Single(h.Runner.Requests, r => r.Prompt.Contains("<correction_data>"));
        Assert.Contains(blocker, correction.Prompt);
        var audit = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id));
        Assert.Equal(2, audit.Attempt);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        if (valid)
        {
            Assert.Equal(2, reviews.Count);
            var recheck = Assert.Single(reviews[1].Findings);
            Assert.Equal(("unresolved", "criterion", RuleSeverity.Must), (recheck.Origin, recheck.Grounding, recheck.Severity));
            Assert.Equal("fixed reference", recheck.CriterionEvidence!.Inspection!.Missing);
            Assert.False(reviews[1].Approved);
        }
        else
        {
            Assert.Single(reviews);
            Assert.Contains("review-verdict-correction-exhausted", run.FailureReason);
        }
    }

    [Fact]
    public async Task Only_one_reservation_and_dispatch_can_win_before_a_reply_exists()
    {
        await using var h = new Harness(enabled: false);
        await h.Store.InitializeAsync();
        var run = await h.Store.AddRunAsync("text", "title", PbiSnapshot.Create("body"), "r", "repo");
        var review = await h.Store.AddExecutionAsync(run.Id, "review", "review", "model", task: 1);
        var pending = new VerdictAudit(1, 1, review.Id, "pending",
            [new("F1", "original", "must", null, "missing evidence", "requested")]);
        await using var competitor = new Storage.SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await competitor.InitializeAsync();
        var wins = await Task.WhenAll(h.Store.TryRecordVerdictAsync(run.Id, pending),
            competitor.TryRecordVerdictAsync(run.Id, pending));
        Assert.Single(wins, won => won);
        var execution = await h.Store.AddExecutionAsync(run.Id, "review-verdict-correction", "review", "model", task: 1);
        await h.Store.BindCorrectionAsync(execution);
        await h.ReopenAsync();
        var saved = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id));
        Assert.Equal(execution.Id, saved.CorrectionExecutionId);
        Assert.Equal("pending", saved.Status);
        Assert.True(await h.Store.HasVerdictAuditAsync(run.Id, 1, 1));
        Assert.False(await h.Store.HasVerdictAuditAsync(run.Id, 1, 2));
        Assert.False(await h.Store.HasVerdictAuditAsync(run.Id, 2, 1));
        Assert.False(await h.Store.TryRecordVerdictAsync(run.Id, pending));
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Store.BindCorrectionAsync(execution));
    }

    [Fact]
    public async Task Interrupted_reservation_survives_reopen_without_another_dispatch()
    {
        await using var h = new Harness(enabled: false, maxAttempts: 3);
        var fallback = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => call.Request.Role != "review" ? fallback(call, index, ct)
            : Task.FromResult(call.Request.Prompt.Contains("<correction_data>")
                ? new AgentResult(false, "usage limited", 0, 0, null, true) : Answer(Invalid));
        var run = await h.ExecuteAsync(RunState.Paused);
        await h.ReopenAsync();
        var audit = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id));
        Assert.Equal("interrupted", audit.Status);
        Assert.NotNull(audit.CorrectionExecutionId);
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Contains("review-verdict-correction-exhausted", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Single(h.Runner.Requests, r => r.Role == "implement");
        Assert.Equal(2, h.Runner.Requests.Count(r => r.Role == "review"));
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(h.Workspaces.CommitMessages);
    }
}
