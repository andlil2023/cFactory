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
        const string firstMatch = "src/Order's (next), draft.cs";
        const string laterMatch = "src/Another.cs";
        const string textReason = "Mentioned in specification summary or criterion text.";
        const string investigation = """
            {"summary":"Ask acceptance to check the requirements.","criteria":[{"id":"AC2","text":"Repair is verified","check":"test","how":"Exercise the repaired path"}],"gaps":[],
            "tasks":[{"title":"Initial work","description":"Implement","criteria":["AC2"]}]}
            """;
        const string ruleText = "Task-path rule for task and final review.";
        const string finalRuleText = "Current status rule for final review.";
        await using var h = new Harness(enabled: false, routing: "changed-files", reviewers:
            [new() { Name = "acceptance", Paths = [] }, new() { Name = "code-quality", Model = "opus", Paths = ["src/**/*.cs"] },
             new() { Name = skipped, PromptFile = "unused.md", Paths = ["ops/**"] }]);
        await h.WriteRuleAsync("task-path", $"---\nkind: review\npaths: a.cs\n---\n{ruleText}");
        await h.WriteRuleAsync("status-path", $"---\nkind: review\npaths: current.cs\n---\n{finalRuleText}");
        h.Workspaces.ChangedFiles = [["a.cs"], ["a.cs"], ["a.cs"], ["current.cs"]];
        h.Workspaces.BaseChangedFiles = [[firstMatch, laterMatch]];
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
            if (call.Request.Role == "investigate") return Result(investigation);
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
            Assert.Equal(textReason, snapshot.Decisions[0].Reason);
            Assert.Equal($"Changed file '{firstMatch}' matches pattern 'src/**/*.cs'.", snapshot.Decisions[1].Reason);
            Assert.DoesNotContain(laterMatch, log.Text);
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
        var mapped = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.Evidence!;
        Assert.Equal(saved.SelectMany(r => r.Snapshot.Decisions.Select(d => (r.Snapshot.Round, d.Name, d.Selected, d.Reason))),
            mapped.RoutingRounds.SelectMany(r => r.Selections.Select(d => (r.Round, d.Name, d.Selected, d.Reason))));
        Assert.DoesNotContain(mapped.Reviewers, r => r.Name == skipped);
        Assert.Contains(mapped.Reviewers, r => r.Name == "code-quality" && r.Round == 1 && r.Summary == quality.Summary);
    }

    private static async Task<List<(ReviewerRoutingRound Snapshot, OutputEvent Log)>> RoutingOutputAsync(Harness h, long runId)
    {
        var result = new List<(ReviewerRoutingRound, OutputEvent)>();
        foreach (var execution in (await h.Store.ListExecutionsAsync(runId)).Where(e => e.Stage == ReviewerRoutingRound.Stage))
            result.Add(await ReadRoutingAsync(h, execution));
        return result;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Fix_adds_new_matches_and_retains_eligible_prior_passers_even_across_resume(bool removePasser, bool limitUi)
    {
        var configured = new List<ReviewerConfig>
        {
            new() { Name = "acceptance" }, new() { Name = "code-quality" },
            new() { Name = "test-coverage", Paths = ["src/**"] }, new() { Name = "ui" },
        };
        await using var h = new Harness(enabled: false, routing: "changed-files", reviewers: configured);
        h.Workspaces.BaseChangedFiles = [["src/Old (draft).cs"], ["Views/New (draft).xaml"], ["README.md"]];
        var answer = h.Runner.Handler!;
        var qualityCalls = 0;
        var uiCalls = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (!IsPanel(request)) return await answer(call, index, ct);
            if (IsAcceptance(request)) return Result(AcceptancePass);
            if (request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                && Interlocked.Increment(ref qualityCalls) == 1) return Result(Must);
            if (limitUi && request.Prompt.Contains("You are the ui reviewer.", StringComparison.Ordinal)
                && Interlocked.Increment(ref uiCalls) == 1) return new AgentResult(false, "usage limit", 0, 0, null, true);
            return Result(Pass);
        };

        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var first = Assert.Single(await RoutingOutputAsync(h, run.Id));
        Assert.Equal(1, first.Snapshot.Round);
        Assert.Equal(new[] { ("acceptance", true), ("code-quality", true), ("test-coverage", true), ("ui", false) },
            first.Snapshot.Decisions.Select(d => (d.Name, d.Selected)));
        Assert.Contains("'src/Old (draft).cs' matches pattern 'src/**'", first.Snapshot.Decisions[2].Reason);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var blocker = Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1);
        var passer = Assert.Single(reviews, r => r.Reviewer == "test-coverage" && r.Round == 1);
        Assert.Equal(ReviewStatus.Pass, passer.Status);
        Assert.Empty(passer.Findings);

        await h.ReopenAsync();
        if (removePasser) configured.RemoveAt(2);
        await h.StartLoopAsync();
        Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(run.Id, [$"{blocker.Id}:0"], false, "Fix the guard"))!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, limitUi ? RunState.Paused : RunState.Succeeded);
        var saved = await RoutingOutputAsync(h, run.Id);
        Assert.Equal(new[] { 1, 2 }, saved.Select(r => r.Snapshot.Round));
        Assert.Equal(JsonSerializer.Serialize(first.Snapshot), JsonSerializer.Serialize(saved[0].Snapshot));
        Assert.Equal(first.Log, saved[0].Log);
        var expectedNames = removePasser ? new[] { "acceptance", "code-quality", "ui" }
            : new[] { "acceptance", "code-quality", "test-coverage", "ui" };
        Assert.Equal(expectedNames, saved[1].Snapshot.Decisions.Select(d => d.Name));
        Assert.All(saved[1].Snapshot.Decisions, d => Assert.True(d.Selected));
        Assert.Contains("'Views/New (draft).xaml' matches pattern", saved[1].Snapshot.Decisions[^1].Reason);
        if (!removePasser)
        {
            Assert.Contains("Retained from round 1", saved[1].Snapshot.Decisions[2].Reason);
            Assert.Contains("test-coverage: selected — Retained from round 1", saved[1].Log.Text);
        }
        else Assert.DoesNotContain("test-coverage", saved[1].Log.Text);

        await h.ReopenAsync();
        Assert.Equal(saved.Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)),
            (await RoutingOutputAsync(h, run.Id)).Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)));
        if (limitUi)
        {
            Assert.Equal(expectedNames.Where(n => n != "ui").Order(),
                (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 2).Select(r => r.Reviewer!).Order());
            await h.StartLoopAsync();
            await h.Scheduler.ResumeAsync(run.Id);
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            Assert.Equal(2, (await RoutingOutputAsync(h, run.Id)).Count);
            Assert.Single(h.Notifier.Outputs, o => o.Output.Text.StartsWith("Review panel round 2 routing:", StringComparison.Ordinal));
        }

        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(IsReviewerExecution).ToList();
        Assert.DoesNotContain(executions, e => e.Stage == "review:ui#1");
        var roundTwoExecutions = executions.Where(e => e.Stage.EndsWith("#2", StringComparison.Ordinal)).ToList();
        Assert.Equal(expectedNames.Select(n => $"review:{n}#2").Order(),
            roundTwoExecutions.Where(e => e.State == ExecutionState.Succeeded).Select(e => e.Stage).Order());
        Assert.Equal(expectedNames.Length + (limitUi ? 1 : 0), roundTwoExecutions.Count);
        if (limitUi) Assert.Equal("review:ui#2", Assert.Single(roundTwoExecutions, e => e.State == ExecutionState.Limited).Stage);
        var roundTwoReviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 2).ToList();
        Assert.Equal(expectedNames.Order(), roundTwoReviews.Select(r => r.Reviewer!).Order());
        Assert.All(roundTwoReviews, r => Assert.Equal(ReviewStatus.Pass, r.Status));
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(new[] { $"{blocker.Id}:0" }, decision.Selected);
        Assert.Empty(decision.Dismissed);
        Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1 && t.State == TaskState.Done);
        Assert.Equal(2, h.Workspaces.Calls.Count(c => c == "changed-base"));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("all", true)]
    [InlineData(null, false)]
    [InlineData("all", false)]
    public async Task Committed_round_resumes_only_its_unfinished_retained_reviewer_after_routing_is_turned_off(
        string? mode, bool resumePasses)
    {
        await using var h = new Harness(enabled: false, routing: "changed-files", reviewers:
            [new() { Name = "acceptance" }, new() { Name = "code-quality" },
             new() { Name = "test-coverage", Paths = ["src/**"] }, new() { Name = "ui" }]);
        h.Workspaces.BaseChangedFiles = [["src/Old.cs"], ["Views/New.xaml"]];
        var answer = h.Runner.Handler!;
        var qualityCalls = 0;
        var coverageCalls = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (!IsPanel(request)) return await answer(call, index, ct);
            if (IsAcceptance(request)) return Result(AcceptancePass);
            if (request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                && Interlocked.Increment(ref qualityCalls) == 1) return Result(Must);
            if (request.Prompt.Contains("You are the test-coverage reviewer.", StringComparison.Ordinal))
                return Interlocked.Increment(ref coverageCalls) switch
                {
                    2 => new AgentResult(false, "usage limit", 0, 0, null, true),
                    3 when !resumePasses => Result(Must),
                    _ => Result(Pass),
                };
            return Result(Pass);
        };

        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var blocker = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Status == ReviewStatus.Fail);
        Assert.Equal("code-quality", blocker.Reviewer);
        await h.Scheduler.FixAsync(run.Id, [$"{blocker.Id}:0"], false, "Fix the guard");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Paused);
        var executionsBefore = (await h.Store.ListExecutionsAsync(run.Id)).Where(IsReviewerExecution).ToList();
        var limited = Assert.Single(executionsBefore, e => e.State == ExecutionState.Limited);
        Assert.Equal("review:test-coverage#2", limited.Stage);
        var completed = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 2).ToList();
        Assert.Equal(new[] { "acceptance", "code-quality", "ui" }, completed.Select(r => r.Reviewer!).Order());
        Assert.All(completed, r => Assert.Equal(ReviewStatus.Pass, r.Status));
        var saved = await RoutingOutputAsync(h, run.Id);
        Assert.Equal(new[] { 1, 2 }, saved.Select(r => r.Snapshot.Round));
        var retained = Assert.Single(saved[1].Snapshot.Decisions, d => d.Name == "test-coverage");
        Assert.True(retained.Selected);
        Assert.Contains("Retained from round 1", retained.Reason);

        await h.ReopenAsync(config => config with { ReviewRouting = mode });
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("must reuse the committed decision");
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        if (resumePasses) await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        else await h.WaitForStateOccurrenceAsync(run.Id, RunState.ReviewFailed, 2);

        var lastBeforeResume = executionsBefore.Max(e => e.Id);
        var resumed = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => IsReviewerExecution(e) && e.Id > lastBeforeResume);
        Assert.Equal(limited.Stage, resumed.Stage);
        var roundTwoReviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 2).ToList();
        Assert.Equal(completed.Select(r => JsonSerializer.Serialize(r)),
            roundTwoReviews.Where(r => r.Reviewer != "test-coverage").Select(r => JsonSerializer.Serialize(r)));
        var verdict = Assert.Single(roundTwoReviews, r => r.Reviewer == "test-coverage");
        Assert.Equal(resumed.Id, verdict.ExecutionId);
        Assert.Equal(resumePasses ? ReviewStatus.Pass : ReviewStatus.Fail, verdict.Status);
        Assert.Equal(saved.Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)),
            (await RoutingOutputAsync(h, run.Id)).Select(r => (JsonSerializer.Serialize(r.Snapshot), r.Log.Text)));
        Assert.Single(h.Notifier.Outputs, o => o.Output.Text.StartsWith("Review panel round 2 routing:", StringComparison.Ordinal));
        Assert.Equal(2, h.Workspaces.Calls.Count(c => c == "changed-base"));

        if (!resumePasses)
        {
            Assert.Equal("review panel round 2: test-coverage failed", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
            await h.Scheduler.FixAsync(run.Id, [$"{verdict.Id}:0"], false, "Fix the remaining finding");
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            // No decision had been committed for round three, so the new setting applies there.
            Assert.Equal(new[] { "review:acceptance#3", "review:test-coverage#3" },
                (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage.EndsWith("#3", StringComparison.Ordinal))
                    .Select(e => e.Stage).Order());
            Assert.Equal(2, (await RoutingOutputAsync(h, run.Id)).Count);
            Assert.Equal(2, h.Workspaces.Calls.Count(c => c == "changed-base"));
        }
    }

    [Fact]
    public async Task Reenabled_reviewer_is_retained_from_older_round_even_if_absent_from_the_previous_round()
    {
        var enabledForRepo = new List<string> { "acceptance", "code-quality", "ui" };
        await using var h = new Harness(enabled: false, routing: "changed-files", repoReviewers: enabledForRepo);
        h.Workspaces.BaseChangedFiles = [["View.xaml"], ["a.cs"], ["b.cs"]];
        h.PanelResponse = (name, call) => name == "acceptance" ? AcceptancePass
            : name == "code-quality" && call <= 2 ? Must : Pass;
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "ui" && r.Round == 1).Status);

        await h.ReopenAsync();
        enabledForRepo.Remove("ui");
        await h.StartLoopAsync();
        await h.Scheduler.FixAsync(run.Id, [], true, "First fix");
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.ReviewFailed, 2);

        await h.ReopenAsync();
        enabledForRepo.Add("ui");
        await h.StartLoopAsync();
        await h.Scheduler.FixAsync(run.Id, [], true, "Second fix");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var saved = await RoutingOutputAsync(h, run.Id);
        Assert.Equal(new[] { 1, 2, 3 }, saved.Select(r => r.Snapshot.Round));
        Assert.DoesNotContain(saved[1].Snapshot.Decisions, d => d.Name == "ui");
        var retained = Assert.Single(saved[2].Snapshot.Decisions, d => d.Name == "ui");
        Assert.True(retained.Selected);
        Assert.Contains("Retained from round 1", retained.Reason);
        Assert.Equal(new[] { "review:ui#1", "review:ui#3" },
            (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage.StartsWith("review:ui#", StringComparison.Ordinal)).Select(e => e.Stage));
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
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        Assert.Null(detail.Specification);
        Assert.Empty(detail.Evidence!.Reviewers);
        var mapped = Assert.Single(detail.Evidence.RoutingRounds);
        Assert.Equal(1, mapped.Round);
        Assert.Equal(snapshot.Decisions.Select(d => (d.Name, d.Selected, d.Reason)),
            mapped.Selections.Select(d => (d.Name, d.Selected, d.Reason)));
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
    [InlineData(null)]
    [InlineData("all")]
    public async Task Legacy_fix_reruns_the_finding_owner_and_acceptance_but_not_other_passers(string? mode)
    {
        await using var h = new Harness(enabled: false, routing: mode, reviewers:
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
    [InlineData(null, true, "changed-files", true)]
    [InlineData("all", true, "all", false)]
    [InlineData("changed-files", true, "all", true)]
    [InlineData("all", false, "all", true)]
    [InlineData(null, false, "changed-files", false)]
    public async Task Failed_fix_preserves_the_send_back_dismissal_policy_after_reopening_with_different_settings(
        string? sendBackMode, bool reviewAtSendBack, string reopenMode, bool reviewOnReopen)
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
        h.Config.Repos["r"] = h.Config.Repos["r"] with { ReviewRouting = sendBackMode, Review = reviewAtSendBack };
        var expectCarry = sendBackMode != "changed-files";

        async Task AssertDismissalAsync()
        {
            var stored = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
            Assert.Equal((bool?)expectCarry, stored.CarryDismissalsIntoPendingRound);
            var detail = (await new DtoMapper { Config = h.Config }.BuildDetailAsync(h.Store, run.Id))!;
            var evidence = detail.Evidence!;
            Assert.Empty(evidence.RoutingRounds);
            var decision = Assert.Single(evidence.Decisions);
            Assert.Equal(new[] { $"{sent.Id}:0" }, decision.Selected);
            Assert.Equal(new[] { $"{dismissed.Id}:0" }, decision.Dismissed);
            if (!expectCarry)
                Assert.DoesNotContain(evidence.Reviewers, r => r.Round == 2);
            else
            {
                var carried = Assert.Single(evidence.Reviewers, r => r.Round == 2);
                Assert.Equal(("ui", "passed-by-decision", dismissed.ExecutionId), (carried.Name, carried.Status, carried.ExecutionId));
                Assert.Empty(carried.Findings);
            }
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
            Repos = new() { ["r"] = config.Repos["r"] with { ReviewRouting = reopenMode, Review = reviewOnReopen } },
        });
        await AssertDismissalAsync();
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
    }

    [Fact]
    public async Task V23_upgrade_keeps_the_original_dismissal_without_inventing_a_pending_round_pass()
    {
        await using var h = new Harness(enabled: false, routing: "all", repairFailure: "implement", maxReplans: 0);
        h.PanelResponse = (name, _) => name == "acceptance" ? AcceptancePass : Must;
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var sent = Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1);
        var dismissed = Assert.Single(reviews, r => r.Reviewer == "ui" && r.Round == 1);
        var dismissedRef = $"{dismissed.Id}:0";

        // The source ran in all mode, but the next round would route if the fix reached it.
        await h.ReopenAsync(config => config with { ReviewRouting = "changed-files" });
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
        await using var h = new Harness(routing: "changed-files", review: repo is null);
        h.Workspaces.Throws["changed-base"] = new InvalidOperationException("unexpected routing read");
        var run = await h.BeginAsync(repo);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.DoesNotContain(h.Runner.Requests, r => r.Role == "review");
        Assert.DoesNotContain("changed-base", h.Workspaces.Calls);
        Assert.DoesNotContain("diff-base", h.Workspaces.Calls);
        Assert.Empty(await RoutingOutputAsync(h, run.Id));
        Assert.Empty(await h.Store.ListLegacyReviewRoundEvidenceAsync(run.Id));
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
        Assert.Empty(failedDetail.Evidence!.RoutingRounds);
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
        await using var h = new Harness(enabled: false, routing: "changed-files", repairCapability: !retry, reviewers:
            [new() { Name = "code-quality" }, new() { Name = "ui" }]);
        h.Workspaces.BaseChangedFiles = [["View.xaml"], ["View.xaml"]];
        var answer = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => !IsPanel(call.Request) ? answer(call, index, ct)
            : Task.FromResult(call.Request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                ? new AgentResult(false, "agent failed", 0, 0) : Result(Must));
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var roundOne = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 1).ToList();
        var error = Assert.Single(roundOne, r => r.Reviewer == "code-quality" && r.Status == ReviewStatus.Error);
        var dismissed = Assert.Single(roundOne, r => r.Reviewer == "ui" && r.Status == ReviewStatus.Fail);
        await h.ReopenAsync(config => config with { ReviewRouting = "all", Reviewers = [new() { Name = "ui" }] });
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
            : retry ? config with { ReviewRouting = "changed-files" } : config);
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
        Assert.Equal(upgrade ? 2 : 1, h.Workspaces.Calls.Count(c => c == "changed-base"));
        Assert.Equal(upgrade ? 2 : 1, executions.Count(ReviewerRoutingRound.IsRoutingExecution));
        Assert.Equal(upgrade ? new[] { 1, 2 } : new[] { 1 }, retried.RoutingRounds.Select(r => r.Round));
        if (upgrade)
        {
            // Upgrade preserved the display, but unlike a confirmed completion it does not pin the round to `all`.
            var execution = Assert.Single(executions, e => ReviewPanelStep.IsReviewerExecution(e, 2));
            Assert.Equal("review:ui#2", execution.Stage);
            var verdict = Assert.Single(retried.Reviewers, r => r.Round == 2);
            Assert.Equal(("ui", "pass", execution.Id), (verdict.Name, verdict.Status, verdict.ExecutionId));
        }
        else if (restoreOwner)
        {
            Assert.Equal("all", h.Config.ReviewRoutingFor(h.Config.Repos["r"]));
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

    [Fact]
    public async Task Limited_legacy_round_resumes_only_the_error_owner_even_when_routing_is_enabled()
    {
        await using var h = new Harness(enabled: false, routing: "all", reviewers:
            [new() { Name = "code-quality" }, new() { Name = "ui" }]);
        var answer = h.Runner.Handler!;
        var qualityCalls = 0;
        h.Runner.Handler = (call, index, ct) => !IsPanel(call.Request) ? answer(call, index, ct)
            : Task.FromResult(!call.Request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                ? Result(Pass) : Interlocked.Increment(ref qualityCalls) switch
                {
                    1 => new AgentResult(false, "agent failed", 0, 0),
                    2 => new AgentResult(false, "usage limit", 0, 0, null, true),
                    _ => Result(Pass),
                });
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Status == ReviewStatus.Error);
        await h.Scheduler.FixAsync(run.Id, [$"{error.Id}:error"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Paused);
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2);
        await h.ReopenAsync(config => config with { ReviewRouting = "changed-files" });
        h.Workspaces.BaseChangedFiles = [["View.xaml"]];
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
        var roundTwo = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => ReviewPanelStep.IsReviewerExecution(e, 2)).ToList();
        Assert.Equal(new[] { ("review:code-quality#2", ExecutionState.Limited), ("review:code-quality#2", ExecutionState.Succeeded) },
            roundTwo.Select(e => (e.Stage, e.State)));
        Assert.Equal(ReviewStatus.Pass, Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2).Status);
    }

    [Fact]
    public async Task Routed_round_retains_a_passer_from_an_interrupted_legacy_round_without_a_snapshot()
    {
        await using var h = new Harness(enabled: false, routing: "all", reviewers:
            [new() { Name = "code-quality" }, new() { Name = "ui" }]);
        var answer = h.Runner.Handler!;
        var qualityCalls = 0;
        h.Runner.Handler = (call, index, ct) => !IsPanel(call.Request) ? answer(call, index, ct)
            : Task.FromResult(!call.Request.Prompt.Contains("You are the code-quality reviewer.", StringComparison.Ordinal)
                ? Result(Pass) : Interlocked.Increment(ref qualityCalls) switch
                {
                    1 => new AgentResult(false, "usage limit", 0, 0, null, true),
                    2 => new AgentResult(false, "agent failed", 0, 0),
                    _ => Result(Pass),
                });
        var run = await h.ExecuteAsync(RunState.Paused);
        var uiPass = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "ui");
        Assert.Equal(ReviewStatus.Pass, uiPass.Status);
        await h.ReopenAsync(config => config with { ReviewRouting = "changed-files" });
        h.Workspaces.BaseChangedFiles = [["src/Plain.cs"]];
        await h.StartLoopAsync();
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        await AutomaticFinalReviewRepairTests.AssertNoRoutingAsync(h, run.Id);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "code-quality");
        Assert.Equal(ReviewStatus.Error, error.Status);

        await h.Scheduler.FixAsync(run.Id, [$"{error.Id}:error"], false, null);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var (snapshot, _) = Assert.Single(await RoutingOutputAsync(h, run.Id));
        Assert.Equal(2, snapshot.Round);
        var retained = Assert.Single(snapshot.Decisions, d => d.Name == "ui");
        Assert.True(retained.Selected);
        Assert.Contains("Retained from round 1", retained.Reason);
        var uiExecutions = (await h.Store.ListExecutionsAsync(run.Id))
            .Where(e => e.Stage.StartsWith("review:ui#", StringComparison.Ordinal)).ToList();
        Assert.Equal(new[] { "review:ui#1", "review:ui#2" }, uiExecutions.Select(e => e.Stage));
        Assert.Equal(uiPass.ExecutionId, uiExecutions[0].Id);
        var rerun = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "ui" && r.Round == 2);
        Assert.Equal(uiExecutions[1].Id, rerun.ExecutionId);
        Assert.Equal(ReviewStatus.Pass, rerun.Status);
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
