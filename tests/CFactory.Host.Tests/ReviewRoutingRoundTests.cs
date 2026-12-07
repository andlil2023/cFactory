using System.Text.Json;
using CFactory.Core;
using CFactory.Dashboard;
using Microsoft.Data.Sqlite;
using Harness = CFactory.Host.Tests.AutomaticFinalReviewRepairTests.Harness;

namespace CFactory.Host.Tests;

public sealed class ReviewRoutingRoundTests
{
    private const string Pass = """{"summary":"fine","findings":[]}""";
    private const string AcceptancePass = """{"summary":"accepted","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}""";
    private const string Must = """{"summary":"needs work","findings":[{"severity":"must","file":"a.cs","line":7,"problem":"missing guard","fix":"add guard"}]}""";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static bool IsPanel(AgentRequest r) => r.Role == "review" && r.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);
    private static bool IsReviewerExecution(AgentExecution e) => e.Stage.StartsWith("review:", StringComparison.Ordinal);
    private static AgentResult Result(string text) => new(true, null, 4, 2, text);

    // Old hosts committed the selection as a successful factory execution before dispatch.
    // Seed that on-disk contract rather than keeping the obsolete writer or matcher in the factory.
    private static async Task<Run> QueueWithSavedRoundAsync(Harness h, params ReviewerRoutingDecision[] decisions)
    {
        await h.Store.InitializeAsync();
        var run = await h.Scheduler.SubmitAsync("text", "title", "PBI", "r");
        var execution = await h.Store.AddExecutionAsync(run.Id, ReviewerRoutingRound.Stage, "factory", "");
        await h.Store.AppendOutputAsync(execution.Id, ReviewerRoutingRound.OutputKind,
            JsonSerializer.Serialize(new ReviewerRoutingRound(1, decisions)));
        await h.Store.FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, 0, 0, null);
        return run;
    }

    [Fact]
    public async Task Resumed_old_round_uses_saved_selection_and_new_round_uses_default_policy()
    {
        await using var h = new Harness(enabled: false, reviewers:
            [new() { Name = "code-quality" }, new() { Name = "ui" }, new() { Name = "acceptance" }]);
        var run = await QueueWithSavedRoundAsync(h, new("code-quality", true, "Previously selected"),
            new("ui", false, "No match"), new("acceptance", false, "No match"));
        await h.ReopenAsync();
        h.PanelResponse = (name, count) => name == "acceptance" ? AcceptancePass
            : name == "code-quality" && count == 1 ? Must : Pass;
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var owner = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1);
        Assert.Equal("code-quality", owner.Reviewer);
        await h.Scheduler.FixAsync(run.Id, [$"{owner.Id}:0"], false, "Fix the guard");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(new[] { "acceptance", "code-quality" }, (await h.Store.ListReviewsAsync(run.Id))
            .Where(r => r.Round == 2).Select(r => r.Reviewer).Order());
        Assert.Single(await ReviewerRoutingRound.ListCommittedAsync(h.Store, run.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_panel_does_not_route_and_keeps_config_order_and_criteria_eligibility(bool criteria)
    {
        await using var h = new Harness(investigate: criteria, reviewers:
            [new() { Name = "ui" }, new() { Name = "acceptance" }, new() { Name = "code-quality" },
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

    [Fact]
    public async Task Legacy_fix_reruns_the_finding_owner_and_acceptance_but_not_other_passers()
    {
        await using var h = new Harness(enabled: false, reviewers:
            [new() { Name = "ui" }, new() { Name = "code-quality" }, new() { Name = "acceptance" }]);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        h.PanelResponse = (name, call) => name == "acceptance" ? AcceptancePass
            : name == "code-quality" && call == 1 ? Must : Pass;
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var before = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 1).ToList();
        var owner = Assert.Single(before, r => r.Status == ReviewStatus.Fail);
        Assert.Equal("code-quality", owner.Reviewer);
        Assert.Equal(2, before.Count(r => r.Status == ReviewStatus.Pass));

        await h.Scheduler.FixAsync(run.Id, [$"{owner.Id}:0"], false, "Fix the guard");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Equal(new[] { "review:ui#1", "review:code-quality#1", "review:acceptance#1", "review:code-quality#2", "review:acceptance#2" },
            h.Notifier.Executions.Where(e => e.RunId == run.Id && IsReviewerExecution(e) && e.State == ExecutionState.Running).Select(e => e.Stage));
        var after = await h.Store.ListReviewsAsync(run.Id);
        Assert.Equal(before.Select(r => JsonSerializer.Serialize(r)), after.Where(r => r.Round == 1).Select(r => JsonSerializer.Serialize(r)));
        Assert.Equal(new[] { "acceptance", "code-quality" }, after.Where(r => r.Round == 2).Select(r => r.Reviewer!).Order());
        Assert.All(after.Where(r => r.Round == 2), r => Assert.Equal(ReviewStatus.Pass, r.Status));
        Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1 && t.State == TaskState.Done);
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Failed_fix_preserves_the_send_back_dismissal_policy_after_reopening_with_different_settings(
        bool reviewAtSendBack, bool reviewOnReopen)
    {
        await using var h = new Harness(enabled: false, repairFailure: "implement", maxReplans: 0);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Must;
        var answer = h.Runner.Handler!;
        var fixStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var implementationCalls = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (call.Request.Role == "implement" && Interlocked.Increment(ref implementationCalls) == 2)
            {
                fixStarted.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return await answer(call, index, ct);
        };

        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var before = await h.Store.ListReviewsAsync(run.Id);
        var sent = Assert.Single(before, r => r.Reviewer == "code-quality" && r.Round == 1);
        var dismissed = Assert.Single(before, r => r.Reviewer == "ui" && r.Round == 1);
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Review = reviewAtSendBack };

        async Task AssertDismissalAsync()
        {
            var stored = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
            Assert.True(stored.CarryDismissalsIntoPendingRound);
            var detail = (await new DtoMapper { Config = h.Config }.BuildDetailAsync(h.Store, run.Id))!;
            var evidence = detail.Evidence!;
            Assert.Empty(evidence.RoutingRounds);
            var decision = Assert.Single(evidence.Decisions);
            Assert.Equal(new[] { $"{sent.Id}:0" }, decision.Selected);
            Assert.Equal(new[] { $"{dismissed.Id}:0" }, decision.Dismissed);
            var carried = Assert.Single(evidence.Reviewers, r => r.Round == 2);
            Assert.Equal(("ui", "passed-by-decision", dismissed.ExecutionId), (carried.Name, carried.Status, carried.ExecutionId));
            Assert.Empty(carried.Findings);
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => ReviewPanelStep.IsReviewerExecution(e, 2));
            Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
            Assert.Empty(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id));
        }

        try
        {
            await h.Scheduler.FixAsync(run.Id, [$"{sent.Id}:0"], false, "Fix only the quality finding");
            await fixStarted.Task.WaitAsync(Timeout);
            await AssertDismissalAsync();
        }
        finally
        {
            release.TrySetResult();
        }

        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1).State);
        await AssertDismissalAsync();
        await h.ReopenAsync(config => config with
        {
            Repos = new() { ["r"] = config.Repos["r"] with { Review = reviewOnReopen } },
        });
        await AssertDismissalAsync();
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
    }

    [Fact]
    public async Task V23_upgrade_keeps_the_original_dismissal_without_inventing_a_pending_round_pass()
    {
        await using var h = new Harness(enabled: false, repairFailure: "implement", maxReplans: 0);
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Must;
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var sent = Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1);
        var dismissed = Assert.Single(reviews, r => r.Reviewer == "ui" && r.Round == 1);
        var dismissedRef = $"{dismissed.Id}:0";

        await h.ReopenAsync();
        await h.StartLoopAsync();
        await h.Scheduler.FixAsync(run.Id, [$"{sent.Id}:0"], false, "Fix only the quality finding");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        await h.StopLoopAsync();
        Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1).State);

        // Recreate v23, which kept the decision but did not store its pending destination policy.
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath }.ToString()))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "ALTER TABLE tasks DROP COLUMN assigned_blockers; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; PRAGMA user_version=23;";
            await command.ExecuteNonQueryAsync();
        }
        await h.ReopenAsync();

        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Null(decision.CarryDismissalsIntoPendingRound);
        Assert.Equal(new[] { dismissedRef }, decision.Dismissed);
        Assert.Empty(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => ReviewPanelStep.IsReviewerExecution(e, 2));
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);

        var detail = (await new DtoMapper { Config = h.Config }.BuildDetailAsync(h.Store, run.Id))!;
        var evidence = detail.Evidence!;
        var originalUi = Assert.Single(evidence.Reviewers, r => r.Name == "ui");
        Assert.Equal((1, "fail"), (originalUi.Round, originalUi.Status));
        var finding = Assert.Single(originalUi.Findings);
        Assert.Equal((dismissedRef, "dismissed"), (finding.Ref, finding.Decision));
        Assert.DoesNotContain(evidence.Reviewers, r => r.Round == 2);
        var badges = RunProgress.From(detail.Run, detail, DateTimeOffset.UtcNow).Badges;
        // The failed fix task, not the earlier panel, owns the top card. Its original findings remain in Evidence.
        Assert.DoesNotContain(badges, b => b.Label == "ui" || b.Status == "passed-by-decision");
    }

    [Theory]
    [InlineData("r")]
    [InlineData(null)]
    public async Task Review_disabled_and_summary_only_runs_do_not_route_or_launch_a_panel(string? repo)
    {
        await using var h = new Harness(review: repo is null);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        var run = await h.BeginAsync(repo);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "review");
        Assert.DoesNotContain("changed-base", h.Workspaces.Calls);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), ReviewerRoutingRound.IsRoutingExecution);
        Assert.Empty(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id));
        if (repo is null) Assert.Empty(h.Workspaces.Calls);
        else Assert.Contains("commit", h.Workspaces.Calls);
    }


    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, true, true)]
    public async Task Empty_legacy_destination_preserves_dismissals_and_only_confirmed_completion_pins_retry(
        bool reviewRoundTwo, bool upgrade, bool retry, bool restoreOwner)
    {
        await using var h = new Harness(enabled: false, repairCapability: !retry, reviewers:
            [new() { Name = "code-quality" }, new() { Name = "ui" }]);
        h.Workspaces.BaseChangedFiles = [["View.xaml"], ["View.xaml"]];
        var answer = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => !IsPanel(call.Request) ? answer(call, index, ct)
            : Task.FromResult(call.Request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                ? new AgentResult(false, "agent failed", 0, 0) : Result(Must));
        var run = await QueueWithSavedRoundAsync(h, new("code-quality", true, "Previously selected"), new("ui", true, "Previously selected"));
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        var roundOne = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 1).ToList();
        var error = Assert.Single(roundOne, r => r.Reviewer == "code-quality" && r.Status == ReviewStatus.Error);
        var dismissed = Assert.Single(roundOne, r => r.Reviewer == "ui" && r.Status == ReviewStatus.Fail);
        await h.ReopenAsync(config => config with { Reviewers = [new() { Name = "ui" }] });
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Review = reviewRoundTwo };
        if (retry) h.FlakyStore!.FailSetStateTo = RunState.Succeeded;
        await h.StartLoopAsync();
        var queued = await h.Scheduler.FixAsync(run.Id, [$"{error.Id}:error"], false, "Retry only the error");
        Assert.Equal(RunState.Queued, queued!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, retry ? RunState.Failed : RunState.Succeeded);
        await h.StopLoopAsync();
        if (retry)
        {
            Assert.Contains("cannot write state", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            Assert.Equal(new LegacyReviewRoundEvidence(2, true), Assert.Single(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id)));
        }

        if (upgrade)
        {
            // V21 had the same stored routing, reviews and decisions but no empty-panel evidence table.
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath }.ToString());
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "ALTER TABLE tasks DROP COLUMN assigned_blockers; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; DROP TABLE legacy_review_round_evidence; PRAGMA user_version=21;";
            await cmd.ExecuteNonQueryAsync();
        }
        await h.ReopenAsync(config => restoreOwner
            ? config with { Reviewers = [new() { Name = "code-quality" }, new() { Name = "ui" }] }
            : config);
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        Assert.Equal(retry ? "Failed" : "Succeeded", detail.Run.State);
        var evidence = detail.Evidence!;
        var snapshot = Assert.Single(evidence.RoutingRounds);
        Assert.Equal(1, snapshot.Round);
        Assert.Equal(new[] { "code-quality", "ui" }, snapshot.Selections.Select(s => s.Name));
        Assert.Equal(2, detail.Executions.Count(e => e.Stage.StartsWith("review:", StringComparison.Ordinal)));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => ReviewPanelStep.IsReviewerExecution(e, 2));
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
        Assert.Equal(new[] { $"{dismissed.Id}:0" }, Assert.Single(evidence.Decisions).Dismissed);

        // The all-mode send-back carries the dismissal forward even if the destination panel is disabled.
        var carried = Assert.Single(evidence.Reviewers, r => r.Round == 2);
        Assert.Equal(("ui", "passed-by-decision", dismissed.ExecutionId), (carried.Name, carried.Status, carried.ExecutionId));
        if (reviewRoundTwo)
            Assert.Equal(new LegacyReviewRoundEvidence(2, !upgrade), Assert.Single(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id)));
        else
            Assert.Empty(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id));

        if (!retry) return;

        h.Runner.Handler = (call, index, ct) => IsPanel(call.Request) ? Task.FromResult(Result(Pass)) : answer(call, index, ct);
        await h.StartLoopAsync();
        Assert.Equal(RunState.Queued, (await h.Scheduler.RetryAsync(run.Id, "Retry final verification"))!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var retried = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.Evidence!;
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Equal(new[] { 1 }, retried.RoutingRounds.Select(r => r.Round));
        if (restoreOwner)
        {
            var execution = Assert.Single(executions, e => ReviewPanelStep.IsReviewerExecution(e, 2));
            Assert.Equal(("review:code-quality#2", ExecutionState.Succeeded), (execution.Stage, execution.State));
            var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
            Assert.Equal(("code-quality", ReviewStatus.Pass, execution.Id), (review.Reviewer, review.Status, review.ExecutionId));
            var mapped = Assert.Single(retried.Reviewers, r => r.Round == 2 && r.Name == "code-quality");
            Assert.Equal(("pass", execution.Id), (mapped.Status, mapped.ExecutionId));
            Assert.Equal(JsonSerializer.Serialize(carried),
                JsonSerializer.Serialize(Assert.Single(retried.Reviewers, r => r.Round == 2 && r.Name == "ui")));
        }
        else
        {
            Assert.DoesNotContain(executions, e => ReviewPanelStep.IsReviewerExecution(e, 2));
            Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
            Assert.Equal(JsonSerializer.Serialize(evidence.Reviewers), JsonSerializer.Serialize(retried.Reviewers));
        }
    }

}
