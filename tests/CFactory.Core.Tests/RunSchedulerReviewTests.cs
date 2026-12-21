using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>Repository runs whose repository has review on: the review check after the verify commands.</summary>
public partial class RunSchedulerTests
{
    private static readonly AgentResult Approve = new(true, null, 5, 3, "{\"summary\":\"ok\",\"findings\":[]}");

    private const string SavedValueBlocker = """
        {"severity":"must","problem":"P","origin":"regression","regression":{"trigger":"Save an edited order","failure":"Reload shows the old total"}}
        """;

    private static readonly AgentResult Reject = new(true, null, 5, 3,
        $$"""{"summary":"no","findings":[{{SavedValueBlocker}}]}""");

    private static AgentResult StillFails(long priorExecution) => Reject with
    {
        FinalText = System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = "partially repaired",
            findings = new[] { new
            {
                severity = "must", problem = "The order total is still wrong on reload", origin = "unresolved",
                priorBlockerId = $"R{priorExecution}-B1",
                unresolved = TestRegression(1),
            } },
        }),
    };

    private static object TestRegression(int caseNumber) => new
    {
        trigger = $"Save and reload an order with {caseNumber} items",
        failure = $"The saved total for {caseNumber} items reloads as zero instead of the computed total",
    };

    private static readonly AgentResult Unreadable = new(true, null, 5, 3, "Looks fine.");

    private static void AssertObservableProofGuidance(string prompt, int occurrences = 1)
    {
        Assert.Equal(occurrences, prompt.Split(ObservableProofGuidance.Instruction).Length - 1);
        Assert.Equal(occurrences, prompt.Split("identify the behavior claimed").Length - 1);
        Assert.Equal(occurrences, prompt.Split("what the test observes at the required boundary").Length - 1);
        Assert.Equal(occurrences, prompt.Split("whether its assertion could still pass if that behavior were absent").Length - 1);
    }

    private static async Task AssertReviewReceiptAsync(Harness h, AgentExecution execution, AgentRequest request,
        string[] ruleIds, string? reviewer = null, int? round = null)
    {
        var snapshot = (await h.Store.GetRuleSnapshotAsync(execution.RunId))!;
        var expected = ruleIds.Select(id => Assert.Single(snapshot.Inventory, r => r.Id == id)).ToArray();
        var block = RulePrompt.Block(expected.Select(r => snapshot.Definitions.Rules[r.Position]).ToArray());
        Assert.NotEmpty(block);
        Assert.Contains(block, request.Prompt);
        Assert.Equal("review", execution.Role);
        Assert.Equal(("review", execution.Model, ToolProfile.WorktreeRead), (request.Role, request.Model, request.Tools));
        Assert.Empty(request.AllowedCommands);

        var receipt = Assert.Single(await h.Store.ListRequestPoliciesAsync(execution.RunId), r => r.ExecutionId == execution.Id);
        Assert.True(receipt.Prepared);
        Assert.Equal(RequestDispatchEvidence.RunnerReturned, receipt.Dispatch);
        Assert.Equal(snapshot.Revision, receipt.PolicyRevision);
        Assert.Equal(expected.Select(r => new RequestRuleReference(r.Position, r.Revision)), receipt.IncludedRules!);
        Assert.Equal((reviewer, round), (receipt.Reviewer, receipt.Round));
    }

    private static async Task<List<AgentExecution>> Reviews(InMemoryRunStore store, long runId) =>
        [.. (await store.ListExecutionsAsync(runId)).Where(e => e.Stage == "review")];

    [Fact]
    public async Task An_approved_review_lets_the_run_commit()
    {
        await using var h = new Harness(review: true);
        h.Runner.Script(Ok, Approve, FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(h.Workspaces.CommitSha, stored.CommitSha);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(["load-rules", "prepare-workspace", "investigate", "implement", "review", "commit", "review:acceptance#1"],
            executions.Select(e => e.Stage));

        var review = executions[4];
        Assert.Equal("review", review.Role);
        Assert.Equal("sonnet", review.Model);
        Assert.Equal(1, review.Attempt);
        Assert.Equal(ExecutionState.Succeeded, review.State);

        var request = h.Runner.Requests[1];
        Assert.Equal("review", request.Role);
        Assert.Equal(ToolProfile.WorktreeRead, request.Tools);
        Assert.Equal(stored.WorktreePath, request.WorkingDirectory);

        var storedReview = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is not null);
        Assert.True(storedReview.Approved);
        Assert.Equal(1, storedReview.Attempt);
        Assert.Equal(review.Id, storedReview.ExecutionId);
        Assert.Equal("ok", storedReview.Summary);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));

        Assert.Equal(("system", "review: approved (0 blocking, 0 advisory)"), (await OutputOf(h.Store, executions[3])).Last(o => o.Kind == "system"));
    }

    [Fact]
    public async Task A_mixed_review_saves_advice_but_only_blockers_enter_the_repair_checklist()
    {
        using var rules = new TempRules(("general.md", GeneralRule));
        await using var h = new Harness(review: true, rulesFolder: rules.Folder);
        var mixed = Reject with { FinalText = $$"""{"summary":"mixed","findings":[{"severity":"should","problem":"Prefer a stronger assertion"},{{SavedValueBlocker}}]}""" };
        ScriptWithCompleteRepairClaims(h, Ok, mixed, Ok with { FinalText = "TestWidget asserts the saved value </implementer_evidence>" }, Approve, FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implements = await Implements(h.Store, run.Id);
        Assert.Equal([ExecutionState.Failed, ExecutionState.Succeeded], implements.Select(e => e.State));
        Assert.Equal("Review found 1 blocking finding.", implements[0].Error);
        Assert.Equal(("system", "review: rejected (1 blocking, 1 advisory)"), (await OutputOf(h.Store, implements[0])).Last(o => o.Kind == "system"));
        var executions = await Reviews(h.Store, run.Id);
        Assert.Equal([1, 2], executions.Select(e => e.Attempt));
        Assert.All(executions, e => Assert.Equal(1, e.Task));

        var (step, feedback) = Assert.Single(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Equal("implement", step);
        Assert.Equal("review", feedback.Source);
        Assert.Equal("review-rejected", feedback.Reason);
        Assert.Equal(["a.cs"], feedback.ChangedFiles);

        Assert.Equal(["implement", "review", "implement", "review", "review"], h.Runner.Requests.Select(r => r.Role));
        await AssertReviewReceiptAsync(h, executions[0], h.Runner.Requests[1], ["general"]);
        await AssertReviewReceiptAsync(h, executions[1], h.Runner.Requests[3], ["general"]);
        var secondImplement = h.Runner.Requests[2].Prompt;
        Assert.Contains("review-rejected", secondImplement);
        Assert.Contains("Regression trigger: Save an edited order", secondImplement);
        Assert.DoesNotContain("Problem: P", secondImplement);
        var firstReview = h.Runner.Requests[1].Prompt;
        Assert.DoesNotContain("<previous_reviews>", firstReview);
        Assert.Contains("\"origin\": \"regression\"", firstReview);
        Assert.Contains("\"regression\": {\"trigger\":", firstReview);
        Assert.Contains("regression.trigger", firstReview);
        Assert.Contains("regression.failure", firstReview);
        Assert.DoesNotContain("or a concrete defect with evidence", firstReview);
        var repair = h.Runner.Requests[3].Prompt;
        // Request 3 is the second review of task 1 after the rejection and repair handoff above.
        Assert.Equal("review", h.Runner.Requests[3].Role);
        AssertObservableProofGuidance(firstReview);
        AssertObservableProofGuidance(repair);
        Assert.Contains("regression.trigger and regression.failure", repair);
        Assert.Contains("unresolved.trigger and unresolved.failure", repair);
        Assert.Contains("\"priorBlockerId\"", repair);
        Assert.DoesNotContain("regression.trigger", h.Runner.Requests[4].Prompt);
        var blockerId = $"R{(await Reviews(h.Store, run.Id))[0].Id}-B1";
        const string expectedProblem = "P\nRegression trigger: Save an edited order\nObservable failure: Reload shows the old total";
        Assert.Contains(blockerId, feedback.Details);
        Assert.Contains(expectedProblem, feedback.Details);
        Assert.Contains(blockerId, secondImplement);
        Assert.Equal((await Reviews(h.Store, run.Id))[0].Id, feedback.ReviewExecutionId);
        Assert.Contains("<task_review_checklist>", secondImplement);
        Assert.DoesNotContain("<task_review_checklist>", h.Runner.Requests[0].Prompt);
        Assert.Contains("provide specific evidence or a reason for dispute for each current ID", secondImplement);
        Assert.Contains("Lack of shell access is not a blocker to editing", secondImplement);
        Assert.Contains("do not claim an unobserved pass", secondImplement);
        Assert.DoesNotContain("Use the review blockers below as a repair checklist", secondImplement);
        Assert.Contains($"\"blockerId\": \"{blockerId}\"", repair);
        Assert.Contains("TestWidget asserts the saved value", repair);
        Assert.Equal(2, repair.Split("</task_repair_claims>").Length);
        Assert.DoesNotContain("<implementer_evidence>", repair);
        Assert.DoesNotContain("<implementer_evidence>", h.Runner.Requests[1].Prompt);

        var saved = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task is not null).ToArray();
        Assert.Equal([false, true], saved.Select(r => r.Approved));
        Assert.Collection(saved[0].Findings,
            f => { Assert.Equal(RuleSeverity.Should, f.Severity); Assert.Equal("Prefer a stronger assertion", f.Problem); },
            f =>
            {
                Assert.Equal(RuleSeverity.Must, f.Severity);
                Assert.Null(f.Rule);
                Assert.Null(f.Criterion);
                Assert.Equal(expectedProblem, f.Problem);
            });
        Assert.DoesNotContain("Prefer a stronger assertion", feedback.Details);
        using var checklist = System.Text.Json.JsonDocument.Parse(
            secondImplement.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        var entry = Assert.Single(checklist.RootElement.EnumerateArray());
        Assert.Equal(blockerId, entry.GetProperty("id").GetString());
        Assert.Equal(expectedProblem, entry.GetProperty("finding").GetProperty("problem").GetString());
    }

    [Fact]
    public async Task Four_criterion_blockers_and_advice_reach_the_repair_checklist()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Commands.OnRun = WriteReviewReport;
        h.Runner.AnswersInvestigation = false;
        var verdict = Reject with { FinalText = """
            {"summary":"mixed","findings":[
              {"severity":"must","criterion":"AC1","problem":"defect","fix":"Add a regression test","criterionEvidence":{"kind":"defect","trigger":"save twice","failure":"wrong total"}},
              {"severity":"must","criterion":"AC1","problem":"omitted result"},
              {"severity":"must","criterion":"AC1","problem":"inspected gap","criterionEvidence":{"kind":"test-gap","trigger":"save twice","failure":"fee unverified","inspection":{"result":"gap-found","inspectedTests":["Orders.Save"],"missing":"fee assertion"}}},
              {"severity":"must","criterion":"AC1","problem":"no tests","criterionEvidence":{"kind":"test-gap","trigger":"cancel twice","failure":"fee unverified","inspection":{"result":"no-tests-found","searched":"tests/orders","missing":"cancellation test"}}},
              {"severity":"must","criterion":"AC1","problem":"fourth","criterionEvidence":{"kind":"defect","trigger":"reload","failure":"old total"}}
            ]}
            """ };
        h.Runner.Handler = (call, index, _) => Task.FromResult(index switch
        {
            0 => new AgentResult(true, null, 0, 0, """{"summary":"scope","criteria":[{"id":"AC1","text":"Save","check":"test"}],"gaps":[]}"""),
            1 => Ok,
            2 => verdict,
            3 => Approve with { FinalText = """{"corrections":[{"id":"F2","status":"downgraded","justification":"Omitted output is not proof of missing tests."}]}""" },
            4 => CompleteRepairClaims(call.Request, Ok),
            5 => Approve,
            _ => FinalApprove,
        });
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var saved = (await h.Store.ListReviewsAsync(run.Id)).First(r => r.Task is not null);
        Assert.False(saved.Approved);
        Assert.Equal(new[] { RuleSeverity.Must, RuleSeverity.Should, RuleSeverity.Must, RuleSeverity.Must, RuleSeverity.Must }, saved.Findings.Select(f => f.Severity));
        Assert.NotNull(saved.Findings[1].CriterionDemotionReason);
        Assert.Equal("defect", saved.Findings[0].CriterionEvidence!.Kind);
        Assert.Equal("gap-found", saved.Findings[2].CriterionEvidence!.Inspection!.Result);
        Assert.Equal("no-tests-found", saved.Findings[3].CriterionEvidence!.Inspection!.Result);
        var implements = await Implements(h.Store, run.Id);
        Assert.Equal(ExecutionState.Failed, implements[0].State);
        Assert.Equal("Review found 4 blocking findings.", implements[0].Error);
        var prompt = h.Runner.Requests[4].Prompt;
        using var checklist = System.Text.Json.JsonDocument.Parse(prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        var entries = checklist.RootElement.EnumerateArray().ToArray();
        Assert.Equal(4, entries.Length);
        var blockers = saved.Findings.Where(f => f.Severity == RuleSeverity.Must).ToArray();
        for (var i = 0; i < entries.Length; i++)
        {
            Assert.Equal($"R{saved.ExecutionId}-B{i + 1}", entries[i].GetProperty("id").GetString());
            Assert.Equal(blockers[i].Problem, entries[i].GetProperty("finding").GetProperty("problem").GetString());
        }
        Assert.DoesNotContain("omitted result", prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        Assert.Equal("review", h.Runner.Requests[5].Role);
        Assert.Contains("omitted result", h.Runner.Requests[3].Prompt);
        Assert.DoesNotContain("inspected gap", h.Runner.Requests[3].Prompt);
    }

    [Fact]
    public async Task Full_saved_checklist_survives_verification_repair_and_display_caps()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest, investigate: false, maxAttempts: 2, maxVerifyRepairs: 1);
        var longText = new string('x', 2200);
        var findings = new List<object>();
        for (var i = 0; i < 4; i++)
        {
            findings.Add(new { severity = "must", rule = "security", criterion = "AC" + i, file = "src/a.cs", line = i + 1,
                problem = longText + i, fix = longText + " assert exact saved value " + i,
                origin = "regression", regression = TestRegression(i + 1) });
            if (i == 0) findings.Add(new { severity = "should", problem = "advice" });
        }
        var verdict = new AgentResult(true, null, 0, 0, System.Text.Json.JsonSerializer.Serialize(new { summary = "no", findings }));
        h.Runner.Handler = async (call, index, _) => index switch
        {
            1 => verdict,
            4 => StillFails((await Reviews(h.Store, 1))[0].Id),
            _ => CompleteRepairClaims(call.Request, Ok),
        };
        h.Commands.On(Build, FakeCommand.Pass(), FakeCommand.Fail(1, "synthetic compiler error"), FakeCommand.Pass());
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var saved = (await h.Store.ListReviewsAsync(run.Id)).First(r => r.Task is not null);
        var feedback = (await h.Store.ListFeedbackAsync(run.Id)).First(f => f.Feedback.Reason == ReviewFeedback.Reason).Feedback;
        Assert.DoesNotContain("assert exact saved value 3", feedback.Details);
        Assert.Equal(5, h.Runner.Requests.Count);
        foreach (var prompt in new[] { h.Runner.Requests[2].Prompt, h.Runner.Requests[3].Prompt })
        {
            var json = prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0];
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var entries = doc.RootElement.EnumerateArray().ToArray();
            var expected = saved.Findings.Where(f => f.Severity == RuleSeverity.Must).ToArray();
            Assert.Equal(expected.Length, entries.Length);
            var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            for (var i = 0; i < entries.Length; i++)
            {
                Assert.Equal($"R{saved.ExecutionId}-B{i + 1}", entries[i].GetProperty("id").GetString());
                Assert.Equal(expected[i], System.Text.Json.JsonSerializer.Deserialize<ReviewFinding>(entries[i].GetProperty("finding").GetRawText(), options));
            }
        }
        Assert.Contains("synthetic compiler error", h.Runner.Requests[3].Prompt);
        Assert.Null((await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }

    [Fact]
    public async Task Latest_rejection_supersedes_earlier_review_but_keeps_history()
    {
        await using var h = new Harness(review: true, investigate: false, maxAttempts: 3);
        h.Runner.Handler = async (call, index, _) => index switch
        {
            1 => Reject,
            3 or 5 => StillFails((await h.Store.ListReviewsAsync(1)).Last(r => r.Task is not null).ExecutionId),
            _ => CompleteRepairClaims(call.Request, Ok),
        };
        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task is not null).ToArray();
        var prompt = h.Runner.Requests[4].Prompt;
        var priorBlockerId = $"R{reviews[0].ExecutionId}-B1";
        Assert.Contains(priorBlockerId, prompt.Split("<previous_attempts>")[1].Split("</previous_attempts>")[0]);
        using var checklist = System.Text.Json.JsonDocument.Parse(
            prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
        var entry = Assert.Single(checklist.RootElement.EnumerateArray());
        Assert.Equal($"R{reviews[1].ExecutionId}-B1", entry.GetProperty("id").GetString());
        var finding = System.Text.Json.JsonSerializer.Deserialize<ReviewFinding>(entry.GetProperty("finding").GetRawText(),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Equal(Assert.Single(reviews[1].Findings), finding);
        Assert.Contains($"Recheck of {priorBlockerId}", finding!.Problem);
        Assert.DoesNotContain("Use the review blockers below", prompt);
        Assert.Contains("not superseded review findings", prompt);
        Assert.Equal(6, h.Runner.Requests.Count);
    }

    [Fact]
    public async Task The_reviewer_sees_the_pbi_the_diff_and_the_matching_rules()
    {
        using var rules = new TempRules(
            ("general.md", GeneralRule),
            ("api.md", "---\nkind: review\npaths: [\"src/Api/**\"]\n---\nKeep the API stable.\n"));
        await using var h = new Harness(review: true, rulesFolder: rules.Folder);
        h.Runner.Script(Ok, Approve, FinalApprove);
        h.Workspaces.ChangedFiles = [["src/Web/a.cs"]];
        h.Workspaces.Diff = "diff --git a/x b/x\n+new";

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var prompt = h.Runner.Requests[1].Prompt;
        Assert.Contains("the PBI body", prompt);
        Assert.Contains("diff --git a/x b/x\n+new", prompt);
        Assert.Contains("src/Web/a.cs", prompt);
        Assert.Contains("<rule id=\"general\"", prompt);
        Assert.DoesNotContain("<rule id=\"api\"", prompt);
        Assert.DoesNotContain("Keep the API stable.", prompt);

        var review = Assert.Single(await Reviews(h.Store, run.Id));
        await AssertReviewReceiptAsync(h, review, h.Runner.Requests[1], ["general"]);
        Assert.Equal(("system", "rules: general"), (await OutputOf(h.Store, review))[1]);
        Assert.Equal(["general"], Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is not null).Rules);
    }

    [Fact]
    public async Task Review_does_not_run_when_a_verify_command_failed()
    {
        await using var h = new Harness(review: true, verify: BuildAndTest);
        h.Runner.Script(Ok, Approve);
        h.Commands.On(Build, FakeCommand.Fail(1, "error"));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "review");
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(await Reviews(h.Store, run.Id));
    }

    [Fact]
    public async Task Attempts_used_up_on_review_fail_the_run()
    {
        await using var h = new Harness(review: true, maxAttempts: 2);
        h.Runner.Handler = async (call, index, _) => index switch
        {
            1 => Reject,
            3 => StillFails((await Reviews(h.Store, 1))[0].Id),
            _ => CompleteRepairClaims(call.Request, Ok),
        };

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.StartsWith("Step 'implement' did not succeed after 2 attempts: Review found 1 blocking finding. Repair blockers: 1 unresolved.", stored.FailureReason);
        var latest = (await h.Store.ListReviewsAsync(run.Id)).Last();
        Assert.Contains($"R{latest.ExecutionId}-B1", stored.FailureReason);
        Assert.Null(stored.CommitSha);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.Equal(4, h.Runner.Calls.Count);
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Count);
    }

    [Fact]
    public async Task Review_is_off_when_the_repository_says_so()
    {
        await using var h = new Harness(review: false);
        h.Runner.Script(Ok);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.DoesNotContain("review", (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage));
        Assert.Equal(h.Workspaces.CommitSha, (await h.Store.GetRunAsync(run.Id))!.CommitSha);
        Assert.Single(h.Runner.Calls);
        Assert.DoesNotContain("diff", h.Workspaces.Calls);
    }

    [Fact]
    public async Task A_reviewer_error_fails_the_run_without_retry()
    {
        await using var h = new Harness(review: true);
        h.Runner.Script(Ok, new AgentResult(false, "usage limit", 2, 1));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'review' failed: usage limit", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        Assert.Single(await Implements(h.Store, run.Id));
        var review = Assert.Single(await Reviews(h.Store, run.Id));
        Assert.Equal(ExecutionState.Failed, review.State);
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Equal(2, h.Runner.Calls.Count);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_unreadable_verdict_is_reviewed_once_more()
    {
        using var rules = new TempRules(("naming.md", "---\nkind: review\nseverity: should\n---\nUse descriptive names.\n"),
            ("general.md", GeneralRule));
        await using var h = new Harness(review: true, rulesFolder: rules.Folder);
        var readable = Approve with { FinalText = """
            Review complete.
            ```json
            {"summary":"minor","findings":[{"severity":"must","rule":"NAMING","file":"a.cs","line":1,"problem":"Rename x."}]}
            ```
            """ };
        h.Runner.Script(Ok, Unreadable, readable, FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var reviews = await Reviews(h.Store, run.Id);
        Assert.Equal([1, 1], reviews.Select(e => e.Attempt));
        var requests = h.Runner.Requests.Where(r => r.Role == "review" && !IsFinalReview(r)).ToArray();
        Assert.Equal(2, requests.Length);
        Assert.StartsWith(requests[0].Prompt, requests[1].Prompt);
        Assert.Contains("Previous verdict was unreadable", requests[1].Prompt);
        Assert.Contains("findings array", requests[1].Prompt);
        Assert.NotEqual(reviews[0].Id, reviews[1].Id);
        for (var i = 0; i < requests.Length; i++)
        {
            Assert.Equal(1, reviews[i].Task);
            await AssertReviewReceiptAsync(h, reviews[i], requests[i], ["general", "naming"]);
        }
        var saved = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is not null);
        Assert.Equal(1, saved.Task);
        Assert.Equal(1, saved.Attempt);
        Assert.Equal(reviews[1].Id, saved.ExecutionId);
        Assert.Equal("minor", saved.Summary);
        var audit = Assert.Single(await h.Store.ListVerdictAuditsAsync(run.Id));
        Assert.Null(audit.CorrectionExecutionId);
        Assert.Equal("policy", Assert.Single(audit.Decisions).Action);
        Assert.Equal(["general", "naming"], saved.Rules);
        Assert.Equal(new ReviewFinding(RuleSeverity.Should, "naming", "a.cs", 1, "Rename x.", null), Assert.Single(saved.Findings));
        Assert.True(saved.Approved);
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Contains(("system", "review: verdict unreadable, running the review once more"), await OutputOf(h.Store, implement));
    }

    [Fact]
    public async Task Two_unreadable_verdicts_fail_the_run()
    {
        await using var h = new Harness(review: true);
        h.Runner.Script(Ok, Unreadable, Unreadable);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        Assert.Equal("Step 'review' failed: review produced no verdict", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
        var implementation = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Null(await h.Store.GetPassHistoryAsync(run.Id, implementation.Task));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(3, h.Runner.Calls.Count);
        await AssertNoExecutionRunningAsync(h.Store, run.Id);
    }

    [Fact]
    public async Task An_ungrounded_must_requires_an_explicit_downgrade_before_approval()
    {
        await using var h = new Harness(review: true);
        h.Runner.Script(Ok, new AgentResult(true, null, 5, 3,
            "{\"summary\":\"minor\",\"findings\":[{\"severity\":\"must\",\"file\":\"a.cs\",\"problem\":\"Rename x.\"}]}"),
            Approve with { FinalText = """{"corrections":[{"id":"F1","status":"downgraded","justification":"Only a naming preference."}]}""" },
            FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Task is not null);
        Assert.True(review.Approved);
        Assert.Equal(new ReviewFinding(RuleSeverity.Should, null, "a.cs", null, "Rename x.", null), Assert.Single(review.Findings));
        Assert.Empty(await h.Store.ListFeedbackAsync(run.Id));
        Assert.Single(await Reviews(h.Store, run.Id));
        Assert.Equal(["implement", "review", "review", "review"], h.Runner.Requests.Select(r => r.Role));
        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal(("system", "review: approved (0 blocking, 1 advisory)"), (await OutputOf(h.Store, implement)).Last(o => o.Kind == "system"));
    }

    [Fact]
    public async Task Stop_during_review_stops_the_run()
    {
        await using var h = new Harness(review: true);
        h.Runner.Handler = async (_, index, ct) =>
        {
            if (index == 0) return Ok;
            await Task.Delay(Timeout.Infinite, ct);
            return Approve;
        };

        var run = await h.SubmitRepoRunAsync();
        var reviewCall = await h.Runner.WaitForCallAsync(1);
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Null(stored.FailureReason);
        Assert.Null(stored.CommitSha);
        Assert.True(reviewCall.SawCancellation);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Implements(h.Store, run.Id)).State);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await Reviews(h.Store, run.Id)).State);
        Assert.DoesNotContain("commit", h.Workspaces.Calls);
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
    }

    [Fact]
    public async Task Tokens_are_recorded_per_execution()
    {
        await using var h = new Harness(review: true);
        h.Runner.Script(Ok, Approve, FinalApprove);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var implement = Assert.Single(await Implements(h.Store, run.Id));
        Assert.Equal((11, 7), (implement.InputTokens, implement.OutputTokens));
        var review = Assert.Single(await Reviews(h.Store, run.Id));
        Assert.Equal((5, 3), (review.InputTokens, review.OutputTokens));
    }
}
