using System.Text.Json;
using CFactory.Core;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class ReviewRoutingRoundTests
{
    private const string Pass = """{"summary":"fine","findings":[]}""";
    private const string AcceptancePass = """{"summary":"accepted","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}""";
    private const string Must = """{"summary":"needs work","findings":[{"severity":"must","file":"a.cs","line":7,"problem":"missing guard","fix":"add guard"}]}""";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static bool IsPanel(AgentRequest r) => r.Role == "review" && r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);
    private static bool IsAcceptance(AgentRequest r) => r.Prompt.Contains("You are the acceptance reviewer.", StringComparison.Ordinal);
    private static bool IsReviewerExecution(AgentExecution e) => e.Stage.StartsWith("review:", StringComparison.Ordinal);
    private static AgentResult Result(string text) => new(true, null, 4, 2, text);

    private static async Task<(ReviewerRoutingRound Snapshot, OutputEvent Log)> ReadRoutingAsync(Harness h, AgentExecution execution)
    {
        Assert.Equal("factory", execution.Role);
        Assert.Equal(ExecutionState.Succeeded, execution.State);
        var outputs = await h.Store.ListOutputAsync(execution.Id);
        var payload = Assert.Single(outputs, o => o.Kind == ReviewerRoutingRound.OutputKind);
        var snapshot = JsonSerializer.Deserialize<ReviewerRoutingRound>(payload.Text)!;
        var log = Assert.Single(outputs, o => o.Kind == "system" && o.Text.StartsWith($"Review panel round {snapshot.Round} routing:", StringComparison.Ordinal));
        Assert.True(payload.Seq < log.Seq);
        return (snapshot, log);
    }

    [Theory]
    [InlineData("pass", RunState.Succeeded, ReviewStatus.Pass)]
    [InlineData("finding", RunState.ReviewFailed, ReviewStatus.Fail)]
    [InlineData("error", RunState.ReviewFailed, ReviewStatus.Error)]
    public async Task Persists_and_announces_the_plan_before_parallel_dispatch_and_judges_only_selected_reviewers(
        string outcome, RunState expectedState, ReviewStatus expectedStatus)
    {
        const string skipped = "ops, 'release': audit";
        const string path = "src/Order's (next), draft.cs";
        const string ruleText = "Task-path rule for task and final review.";
        const string finalRuleText = "Current status rule for final review.";
        await using var h = new Harness(enabled: false, routing: "changed-files", reviewers:
            [new() { Name = "acceptance" }, new() { Name = "code-quality", Model = "opus", Paths = ["src/**/*.cs"] },
             new() { Name = skipped, PromptFile = "unused.md", Paths = ["ops/**"] }]);
        await h.WriteRuleAsync("task-path", $"---\nkind: review\npaths: a.cs\n---\n{ruleText}");
        await h.WriteRuleAsync("status-path", $"---\nkind: review\npaths: current.cs\n---\n{finalRuleText}");
        h.Workspaces.ChangedFiles = [["a.cs"], ["a.cs"], ["a.cs"], ["current.cs"]];
        h.Workspaces.BaseChangedFiles = [[path]];
        h.Workspaces.BaseDiff = "whole-branch-diff-marker";
        h.Workspaces.Diff = "task-diff-marker";
        var answer = h.Runner.Handler!;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var arrived = 0;
        var announcedBeforeEntry = 0;
        var qualityCalls = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (!IsPanel(call.Request)) return await answer(call, index, ct);
            if (h.Notifier.Outputs.Any(o => o.Output.Kind == "system"
                && o.Output.Text.StartsWith("Review panel round 1 routing:", StringComparison.Ordinal)))
                Interlocked.Increment(ref announcedBeforeEntry);
            if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
            // No reviewer can return until the test observes both parallel calls and the durable plan.
            await release.Task.WaitAsync(ct);
            if (IsAcceptance(call.Request)) return Result(AcceptancePass);
            if (Interlocked.Increment(ref qualityCalls) != 1) return Result(Pass);
            return outcome switch
            {
                "finding" => Result(Must),
                "error" => new AgentResult(false, "agent failed", 0, 0),
                _ => Result(Pass),
            };
        };

        var run = await h.BeginAsync();
        try
        {
            await both.Task.WaitAsync(Timeout);
            Assert.Equal(2, announcedBeforeEntry);
            var executions = await h.Store.ListExecutionsAsync(run.Id);
            var record = Assert.Single(executions, e => e.Stage == ReviewerRoutingRound.Stage);
            var (snapshot, log) = await ReadRoutingAsync(h, record);
            Assert.Equal(1, snapshot.Round);
            Assert.Equal(new[] { ("acceptance", true), ("code-quality", true), (skipped, false) },
                snapshot.Decisions.Select(d => (d.Name, d.Selected)));
            Assert.Contains($"Changed file '{path}' matches pattern 'src/**/*.cs'", snapshot.Decisions[1].Reason);
            foreach (var decision in snapshot.Decisions)
                Assert.Contains($"{decision.Name}: {(decision.Selected ? "selected" : "not run")} — {decision.Reason}", log.Text);
            Assert.Contains(h.Notifier.Outputs, o => o.RunId == run.Id && o.Output == log);
            Assert.Equal(new[] { "review:acceptance#1", "review:code-quality#1" }, executions.Where(IsReviewerExecution).Select(e => e.Stage).Order());
            Assert.All(executions.Where(IsReviewerExecution), e => Assert.True(record.Id < e.Id && e.State == ExecutionState.Running));
            Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer is not null);
            var requests = h.Runner.Requests.Where(IsPanel).ToList();
            Assert.Equal("sonnet", Assert.Single(requests, IsAcceptance).Model);
            Assert.Equal("opus", Assert.Single(requests, r => !IsAcceptance(r)).Model);
            Assert.All(requests, r =>
            {
                Assert.Equal(ToolProfile.WorktreeRead, r.Tools);
                Assert.Contains("whole-branch-diff-marker", r.Prompt);
                Assert.DoesNotContain("task-diff-marker", r.Prompt);
                Assert.Contains(ruleText, r.Prompt);
                Assert.Contains(finalRuleText, r.Prompt);
            });
            var taskReview = Assert.Single(h.Runner.Requests, r => r.Role == "review" && !IsPanel(r));
            Assert.Contains("task-diff-marker", taskReview.Prompt);
            Assert.Contains(ruleText, taskReview.Prompt);
            Assert.DoesNotContain(finalRuleText, taskReview.Prompt);
            Assert.Equal(new[] { "changed", "changed", "diff", "changed", "commit", "changed-base", "changed", "diff-base" },
                h.Workspaces.Calls.Where(c => c is "changed" or "changed-base" or "commit" or "diff" or "diff-base"));
        }
        finally
        {
            release.TrySetResult();
        }

        await h.Notifier.WaitForRunStateAsync(run.Id, expectedState);
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Reviewer is not null).ToList();
        Assert.Equal(2, reviews.Count);
        var acceptance = Assert.Single(reviews, r => r.Reviewer == "acceptance");
        Assert.Equal(ReviewStatus.Pass, acceptance.Status);
        Assert.True(Assert.Single(acceptance.Criteria).Met);
        var quality = Assert.Single(reviews, r => r.Reviewer == "code-quality");
        Assert.Equal(expectedStatus, quality.Status);
        Assert.Equal("opus", quality.Model);
        if (expectedState == RunState.ReviewFailed)
        {
            Assert.Equal("review panel round 1: code-quality failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            if (expectedStatus == ReviewStatus.Error) Assert.Empty(quality.Findings);
            else Assert.Equal("missing guard", Assert.Single(quality.Findings).Problem);
            // Send back *all* blocking items: there must be exactly the real finding or error, never a skip.
            await h.Scheduler.FixAsync(run.Id, [], true, "send back real blockers");
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
            Assert.Equal(new[] { $"{quality.Id}:{(expectedStatus == ReviewStatus.Error ? "error" : "0")}" }, decision.Selected);
            Assert.Empty(decision.Dismissed);
            Assert.Equal(expectedStatus == ReviewStatus.Error ? 1 : 2, (await h.Store.ListTasksAsync(run.Id)).Count);
        }

        var saved = await RoutingOutputAsync(h, run.Id);
        Assert.Equal(expectedState == RunState.ReviewFailed ? 2 : 1, saved.Count);
        Assert.Equal(Enumerable.Range(1, saved.Count), saved.Select(r => r.Snapshot.Round));
        // Both the structured reasons and readable system output must round-trip through SQLite.
        await h.ReopenAsync();
        Assert.Equal(saved.Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)),
            (await RoutingOutputAsync(h, run.Id)).Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)));
    }

    private static async Task<List<(ReviewerRoutingRound Snapshot, OutputEvent Log)>> RoutingOutputAsync(Harness h, long runId)
    {
        var result = new List<(ReviewerRoutingRound, OutputEvent)>();
        foreach (var execution in (await h.Store.ListExecutionsAsync(runId)).Where(e => e.Stage == ReviewerRoutingRound.Stage))
            result.Add(await ReadRoutingAsync(h, execution));
        return result;
    }

    [Theory]
    [InlineData("unsupported")]
    [InlineData("failed")]
    [InlineData("empty")]
    public async Task Uncertain_routing_dispatches_even_a_reviewer_with_restrictive_paths(string input)
    {
        await using var h = new Harness(routing: "changed-files", reviewers:
            [new() { Name = "acceptance" }, new() { Name = "ui", Paths = ["only-this/**"] }]);
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Pass;
        if (input == "failed") h.Workspaces.Throws["changed-base"] = new IOException("name read failed");
        if (input == "empty") h.Workspaces.BaseChangedFiles = [[]];

        var run = await h.ExecuteAsync(RunState.Succeeded);
        Assert.Single(h.Workspaces.Calls, c => c == "changed-base");
        Assert.Equal(new[] { "review:acceptance#1", "review:ui#1" },
            (await h.Store.ListExecutionsAsync(run.Id)).Where(IsReviewerExecution).Select(e => e.Stage).Order());
        var snapshot = Assert.Single(await RoutingOutputAsync(h, run.Id)).Snapshot;
        Assert.Equal(2, snapshot.Decisions.Count);
        Assert.All(snapshot.Decisions, d =>
        {
            Assert.True(d.Selected);
            Assert.Contains("conservatively", d.Reason);
        });
    }

    [Fact]
    public async Task All_skipped_panel_records_ineligibility_and_no_match_without_creating_verdicts()
    {
        await using var h = new Harness(routing: "changed-files", investigate: false, reviewers:
            [new() { Name = "ui" }, new() { Name = "acceptance" }]);
        h.Workspaces.BaseChangedFiles = [["README.md"]];
        var run = await h.ExecuteAsync(RunState.Succeeded);
        var (snapshot, log) = Assert.Single(await RoutingOutputAsync(h, run.Id));
        Assert.Collection(snapshot.Decisions,
            d => { Assert.Equal("ui", d.Name); Assert.False(d.Selected); Assert.Contains("No changed file", d.Reason); },
            d => { Assert.Equal("acceptance", d.Name); Assert.False(d.Selected); Assert.Contains("without criteria", d.Reason); });
        Assert.Contains("ui: not run", log.Text);
        Assert.Contains("acceptance: not run", log.Text);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), IsReviewerExecution);
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer is not null);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("all", true)]
    [InlineData(null, false)]
    [InlineData("all", false)]
    public async Task Legacy_panel_does_not_route_and_keeps_config_order_and_criteria_eligibility(string? mode, bool criteria)
    {
        await using var h = new Harness(routing: mode, investigate: criteria, reviewers:
            [new() { Name = "ui", Paths = [] }, new() { Name = "acceptance" }, new() { Name = "code-quality" },
             new() { Name = "edge-cases", Enabled = false }, new() { Name = "test-coverage" }],
            repoReviewers: ["code-quality", "edge-cases", "acceptance", "ui"]);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Pass;

        var run = await h.ExecuteAsync(RunState.Succeeded);
        var reviewStages = h.Notifier.Executions.Where(e => e.RunId == run.Id && IsReviewerExecution(e) && e.State == ExecutionState.Running).Select(e => e.Stage);
        Assert.Equal(criteria ? new[] { "review:ui#1", "review:acceptance#1", "review:code-quality#1" }
            : new[] { "review:ui#1", "review:code-quality#1" }, reviewStages);
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
    }

    [Theory]
    [InlineData("r")]
    [InlineData(null)]
    public async Task Review_disabled_and_summary_only_runs_do_not_route_or_launch_a_panel(string? repo)
    {
        await using var h = new Harness(routing: "changed-files", review: repo is null);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        var run = await h.BeginAsync(repo);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "review");
        Assert.DoesNotContain("changed-base", h.Workspaces.Calls);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
        Assert.Empty(await RoutingOutputAsync(h, run.Id));
        if (repo is null) Assert.Empty(h.Workspaces.Calls);
        else Assert.Contains("commit", h.Workspaces.Calls);
    }

    [Theory]
    [InlineData("changed-base", "workspace tampered: nested repository")]
    [InlineData("diff-base", "required base diff failed")]
    public async Task Unsafe_workspace_or_required_diff_failure_is_not_routing_uncertainty(string operation, string message)
    {
        await using var h = new Harness(routing: "changed-files");
        h.Workspaces.Throws[operation] = new WorkspaceException(message);
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Contains(message, run.FailureReason);
        Assert.Contains(operation, h.Workspaces.Calls);
        Assert.DoesNotContain(h.Runner.Requests, IsPanel);
        Assert.Empty(await RoutingOutputAsync(h, run.Id));
    }

    [Fact]
    public async Task Tamper_at_panel_verification_fails_even_when_acceptance_would_be_ineligible()
    {
        const string message = "workspace tampered before final review";
        await using var h = new Harness(routing: "changed-files", investigate: false, reviewers:
            [new() { Name = "acceptance" }]);
        h.Workspaces.BaseChangedFiles = [null]; // The provider cannot supply routing names.
        // The first verification is before implementation. The second must be the final panel's explicit verification.
        h.Workspaces.ThrowsOnCall["verify"] = (2, new WorkspaceException(message));
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Null(await h.Store.GetSpecificationAsync(run.Id));
        Assert.Contains(message, run.FailureReason);
        Assert.Equal(new[] { "verify", "commit", "verify" }, h.Workspaces.Calls.Where(c => c is "verify" or "commit"));
        Assert.DoesNotContain("changed-base", h.Workspaces.Calls);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
        Assert.DoesNotContain(h.Runner.Requests, IsPanel);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == ReviewerRoutingRound.Stage || IsReviewerExecution(e));
    }

    [Fact]
    public async Task Failure_to_store_routing_output_fails_the_execution_and_prevents_dispatch()
    {
        await using var h = new Harness(routing: "changed-files", repairCapability: false);
        h.FlakyStore!.FailAppendForStage = ReviewerRoutingRound.Stage;
        var run = await h.ExecuteAsync(RunState.Failed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(ExecutionState.Failed, Assert.Single(executions, e => e.Stage == ReviewerRoutingRound.Stage).State);
        Assert.DoesNotContain(executions, IsReviewerExecution);
        Assert.DoesNotContain(h.Runner.Requests, IsPanel);
    }

    [Fact]
    public async Task Readable_log_append_failure_does_not_publish_or_commit_the_draft_on_retry()
    {
        await using var h = new Harness(routing: "changed-files", repairCapability: false, reviewers:
            [new() { Name = "acceptance" }, new() { Name = "ui" }]);
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Pass;
        h.Workspaces.BaseChangedFiles = [["Window.xaml"], ["README.md"]];
        var flaky = h.FlakyStore!;
        flaky.FailAppendForStage = ReviewerRoutingRound.Stage;
        flaky.FailAppendTextPrefix = "Review panel round 1 routing:";

        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.Contains("cannot append output", run.FailureReason);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        var draft = Assert.Single(executions, e => e.Stage == ReviewerRoutingRound.Stage);
        Assert.Equal(ExecutionState.Failed, draft.State);
        var payload = Assert.Single(await h.Store.ListOutputAsync(draft.Id), o => o.Kind == ReviewerRoutingRound.OutputKind);
        var uncommitted = JsonSerializer.Deserialize<ReviewerRoutingRound>(payload.Text)!;
        Assert.True(Assert.Single(uncommitted.Decisions, d => d.Name == "ui").Selected);
        Assert.Empty(await ReviewerRoutingRound.ListCommittedAsync(h.Store, run.Id));
        Assert.DoesNotContain(h.Notifier.Outputs, o => o.Output.ExecutionId == draft.Id);
        Assert.DoesNotContain(executions, IsReviewerExecution);
        Assert.DoesNotContain(h.Runner.Requests, IsPanel);

        var mapper = new DtoMapper();
        var failedDetail = (await mapper.BuildDetailAsync(h.Store, run.Id))!;
        var failedExecution = Assert.Single(failedDetail.Executions, e => e.Id == draft.Id);
        Assert.Equal("Failed", failedExecution.State);
        Assert.Contains("cannot append output", failedExecution.Error);
        Assert.DoesNotContain(failedDetail.Output, o => o.ExecutionId == draft.Id);
        Assert.NotEmpty(failedDetail.Output); // Other steps' output is still visible.

        flaky.FailAppendForStage = null;
        await h.Scheduler.RetryAsync(run.Id, "Retry final review planning");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(2, h.Workspaces.Calls.Count(c => c == "changed-base"));
        var committed = Assert.Single(await ReviewerRoutingRound.ListCommittedAsync(h.Store, run.Id));
        Assert.False(Assert.Single(committed.Decisions, d => d.Name == "ui").Selected);
        var retriedExecutions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal("review:acceptance#1", Assert.Single(retriedExecutions, IsReviewerExecution).Stage);
        var committedExecution = Assert.Single(retriedExecutions, e =>
            ReviewerRoutingRound.IsRoutingExecution(e) && e.State == ExecutionState.Succeeded);
        var detail = (await mapper.BuildDetailAsync(h.Store, run.Id))!;
        Assert.DoesNotContain(detail.Output, o => o.ExecutionId == draft.Id);
        var (snapshot, log) = await ReadRoutingAsync(h, committedExecution);
        Assert.Contains("ui: not run", log.Text);
        Assert.Collection(detail.Output.Where(o => o.ExecutionId == committedExecution.Id),
            o =>
            {
                Assert.Equal(ReviewerRoutingRound.OutputKind, o.Kind);
                Assert.Equal(JsonSerializer.Serialize(snapshot), o.Text);
            },
            o => Assert.Equal(mapper.ToDto(log), o));
    }

    [Fact]
    public async Task Resume_reuses_the_committed_plan_when_changed_names_become_readable()
    {
        await using var h = new Harness(routing: "changed-files", reviewers:
            [new() { Name = "acceptance" }, new() { Name = "ui", Paths = ["ui/**"] }]);
        h.Workspaces.Throws["changed-base"] = new IOException("name read failed");
        var answer = h.Runner.Handler!;
        var uiCalls = 0;
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (!IsPanel(call.Request)) return await answer(call, index, ct);
            if (IsAcceptance(call.Request)) return Result(AcceptancePass);
            if (Interlocked.Increment(ref uiCalls) == 1) return new AgentResult(false, "usage limit", 0, 0, null, true);
            resumed.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Result(Pass);
        };

        var run = await h.ExecuteAsync(RunState.Paused);
        var before = Assert.Single(await RoutingOutputAsync(h, run.Id));
        Assert.All(before.Snapshot.Decisions, d => { Assert.True(d.Selected); Assert.Contains("conservatively", d.Reason); });
        var acceptance = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "acceptance");
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "ui");

        await h.ReopenAsync();
        h.Workspaces.Throws.Remove("changed-base");
        h.Workspaces.BaseChangedFiles = [["README.md"]];
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        try
        {
            await resumed.Task.WaitAsync(Timeout);
            Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(run.Id))!.State);
            var after = Assert.Single(await RoutingOutputAsync(h, run.Id));
            Assert.Equal(JsonSerializer.Serialize(before.Snapshot), JsonSerializer.Serialize(after.Snapshot));
            Assert.Equal(before.Log, after.Log);
            Assert.Single(h.Notifier.Outputs, o => o.Output.Text.StartsWith("Review panel round 1 routing:", StringComparison.Ordinal));
            Assert.Single(h.Workspaces.Calls, c => c == "changed-base");
        }
        finally
        {
            release.TrySetResult();
        }

        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        Assert.Equal(acceptance.Id, Assert.Single(reviews, r => r.Reviewer == "acceptance").Id);
        Assert.Equal(ReviewStatus.Pass, Assert.Single(reviews, r => r.Reviewer == "ui" && r.Round == 1).Status);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "review:acceptance#1");
        Assert.Equal(new[] { ExecutionState.Limited, ExecutionState.Succeeded },
            executions.Where(e => e.Stage == "review:ui#1").OrderBy(e => e.Id).Select(e => e.State));
    }

    [Fact]
    public async Task Cancellation_during_the_optional_read_stops_without_a_plan_or_reviewer()
    {
        await using var h = new Harness(routing: "changed-files");
        h.Workspaces.Delays["changed-base"] = System.Threading.Timeout.InfiniteTimeSpan;
        var run = await h.BeginAsync();
        await h.Workspaces.WaitForCallAsync("changed-base");
        Assert.True(await h.Scheduler.StopAsync(run.Id));
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);
        Assert.DoesNotContain(h.Runner.Requests, IsPanel);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
        Assert.Empty(await RoutingOutputAsync(h, run.Id));
    }
}
