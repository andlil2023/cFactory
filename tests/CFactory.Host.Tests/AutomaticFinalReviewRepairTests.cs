using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using ScriptedRunner = CFactory.Core.Tests.FakeAgentRunner;

namespace CFactory.Host.Tests;

public sealed class AutomaticFinalReviewRepairTests
{
    private const string Investigation = """
        {"summary":"S","criteria":[{"id":"AC2","text":"Repair is verified","check":"test","how":"Exercise the repaired path"}],"gaps":[],
        "tasks":[{"title":"Initial work","description":"Implement","criteria":["AC2"]}]}
        """;
    private const string Pass = """{"summary":"fine","findings":[]}""";
    private const string QualityFail = """
        {"summary":"Quality feedback","findings":[
        {"severity":"must","file":"a.cs","line":7,"problem":"First problem","fix":"First fix"},
        {"severity":"must","file":"b.cs","line":9,"problem":"Second problem","fix":"Second fix"}]}
        """;
    private static string Acceptance(bool met) => met
        ? """{"summary":"Acceptance passed","criteria":[{"id":"AC2","met":true,"reason":"proved"}],"findings":[]}"""
        : """{"summary":"Acceptance feedback","criteria":[{"id":"AC2","met":false,"reason":"Missing evidence"}],"findings":[]}""";

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-auto-panel-" + Guid.NewGuid().ToString("N"));
        private readonly CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        public SqliteRunStore Store { get; }
        public ScriptedRunner Runner { get; } = new() { AnswersInvestigation = false };
        public FakeWorkspaceProvider Workspaces { get; } = new();
        public FakeCommandRunner Commands { get; } = new();
        public RecordingNotifier Notifier { get; } = new();
        public RunScheduler Scheduler { get; }
        public Func<string, int, string>? PanelResponse { get; set; }

        public Harness(bool? enabled = true, int maxRounds = 5, bool persistent = false,
            string? repairFailure = null, bool secondPanelError = false, bool repairCapability = true)
        {
            Directory.CreateDirectory(_root);
            Store = new SqliteRunStore(Path.Combine(_root, "runs.db"), TimeProvider.System);
            var config = new FactoryConfig
            {
                MaxAttempts = 1, MaxReplans = 2, MaxReviewRounds = maxRounds,
                Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(_root, "repo"),
                    Verify = [new VerifyCommand { Name = "verify", Command = "check" }] } },
                Reviewers = [new() { Name = "acceptance" }, new() { Name = "code-quality" }, new() { Name = "ui" }],
            };
            if (enabled is { } optIn) config = config with { AutoFinalReviewRepair = optIn };
            // Delegation intentionally exposes only IRunStore, not the optional atomic capability.
            IRunStore schedulerStore = repairCapability ? Store : new FlakyRunStore(Store);
            var pipelines = new PipelineSelector(schedulerStore, Workspaces, config, Path.Combine(_root, "trees"), Commands,
                new RulesLocation(Path.Combine(_root, "rules"), false));
            Scheduler = new RunScheduler(schedulerStore, Runner, pipelines, Workspaces, config, Notifier, _root,
                passRetryDelay: TimeSpan.Zero);
            var qualityCalls = 0;
            var acceptanceCalls = 0;
            var panelCalls = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
            var implementationCalls = 0;
            var taskReviews = 0;
            if (repairFailure == "verify") Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "broken"));
            Runner.Handler = (call, _, _) =>
            {
                var request = call.Request;
                string? response = null;
                var success = true;
                if (request.Role == "investigate") response = Investigation;
                else if (request.Role == "implement")
                    success = !(Interlocked.Increment(ref implementationCalls) == 2 && repairFailure == "implement");
                else if (request.Role == "review")
                {
                    if (!request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                        response = Interlocked.Increment(ref taskReviews) == 2 && repairFailure == "review" ? QualityFail : Pass;
                    else if (PanelResponse is { } panelResponse)
                    {
                        var owner = new[] { "acceptance", "code-quality", "ui" }.Single(name =>
                            request.Prompt.Contains($"You are the {name} reviewer", StringComparison.Ordinal));
                        response = panelResponse(owner, panelCalls.AddOrUpdate(owner, 1, (_, count) => count + 1));
                    }
                    else if (request.Prompt.Contains("You are the acceptance reviewer", StringComparison.Ordinal))
                        response = Acceptance(Interlocked.Increment(ref acceptanceCalls) > 1 && !persistent);
                    else if (request.Prompt.Contains("You are the code-quality reviewer", StringComparison.Ordinal))
                        response = Interlocked.Increment(ref qualityCalls) == 1 || persistent ? QualityFail
                            : secondPanelError ? "unreadable" : Pass;
                    else response = Pass;
                }
                return Task.FromResult(new AgentResult(success, success ? null : "implementation failed", 4, 2, response));
            };
        }

        public async Task<Run> ExecuteAsync(RunState expected)
        {
            await Store.InitializeAsync();
            var run = await Scheduler.SubmitAsync("text", "title", "PBI", "r");
            _loop = Scheduler.RunLoopAsync(_stop.Token);
            await Notifier.WaitForRunStateAsync(run.Id, expected);
            return (await Store.GetRunAsync(run.Id))!;
        }

        // Unlike WaitForRunStateAsync, distinguish a new failure from a previous round's notification.
        public async Task WaitForStateOccurrenceAsync(long runId, RunState state, int occurrence)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Notifier.StatesOf(runId).Count(s => s == state) < occurrence)
                await Task.Delay(10, timeout.Token);
            Assert.Equal(state, (await Store.GetRunAsync(runId))!.State);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(10));
            _stop.Dispose();
            await Store.DisposeAsync();
            Directory.Delete(_root, true);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task Disabled_panel_failure_retains_manual_behavior(bool? enabled)
    {
        await using var h = new Harness(enabled);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round > 1);
    }

    [Fact]
    public async Task One_combined_repair_runs_normal_checks_and_only_owners_plus_acceptance_rereview()
    {
        await using var h = new Harness();
        var run = await h.ExecuteAsync(RunState.Succeeded);
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(2, tasks.Count);
        var repair = Assert.Single(tasks, t => t.FixRound is not null);
        Assert.Equal(1, repair.FixRound);
        Assert.Equal(TaskState.Done, repair.State);
        foreach (var text in new[] { "Automatic", "round 1", "code-quality", "acceptance", "Quality feedback",
                     "Acceptance feedback", "a.cs:7", "b.cs:9", "First problem", "Second problem", "First fix", "Second fix",
                     "AC2", "Repair is verified", "Check: test", "How: Exercise the repaired path", "Missing evidence" })
            Assert.Contains(text, repair.Description);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Equal(3, decision.Selected.Count);
        Assert.Empty(decision.Dismissed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Equal(2, executions.Count(e => e.Stage == "implement"));
        Assert.Single(executions, e => e.Stage == "review:acceptance#2");
        Assert.Single(executions, e => e.Stage == "review:code-quality#2");
        Assert.DoesNotContain(executions, e => e.Stage == "review:ui#2");
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Task is not null));
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Equal(2, h.Workspaces.CommitMessages.Count);
        Assert.Single(h.Workspaces.Calls, c => c == "create");
        Assert.NotNull(run.CommitSha);
        Assert.NotNull(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
    }

    [Theory]
    [InlineData("implement")]
    [InlineData("verify")]
    [InlineData("review")]
    public async Task Repair_failure_does_not_reach_final_rereview(string failure)
    {
        await using var h = new Harness(repairFailure: failure);
        var run = await h.ExecuteAsync(RunState.Failed);
        Assert.NotNull(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Round > 1);
        Assert.Single(h.Workspaces.CommitMessages);
        Assert.NotNull(run.WorktreePath);
        Assert.NotNull(run.CommitSha);
        Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null).State);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "replan");
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Status == ReviewStatus.Fail);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Empty(decision.Dismissed);
        Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "implement"));
        Assert.Equal(failure == "implement" ? 1 : 2, h.Commands.Requests.Count);
        Assert.Equal(failure == "review" ? 2 : 1,
            (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Task != null));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(5, 1)]
    [InlineData(10, 1)]
    public async Task Persistent_findings_are_bounded_by_one_allocation_and_maximum_rounds(int maxRounds, int repairs)
    {
        await using var h = new Harness(maxRounds: maxRounds, persistent: true);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Equal(1 + repairs, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(repairs, (await h.Store.ListReviewDecisionsAsync(run.Id)).Count);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        Assert.Equal(1 + repairs, reviews.Max(r => r.Round));
        Assert.DoesNotContain(reviews, r => r.Round > maxRounds);
        Assert.Contains(reviews, r => r.Round == 1 + repairs && r.Reviewer == "code-quality" && r.Status == ReviewStatus.Fail);
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
        Assert.NotNull(run.WorktreePath);
        Assert.NotNull(run.CommitSha);
        foreach (var decision in await h.Store.ListReviewDecisionsAsync(run.Id))
        {
            Assert.Equal(ReviewAction.SendBack, decision.Action);
            Assert.Empty(decision.Dismissed);
        }
        Assert.Equal(repairs == 1, await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id) != null);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unreadable_reviewer_blocks_automation_even_with_valid_Must_findings(bool mixed)
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, _) => owner == "ui" ? "unreadable"
            : owner == "code-quality" && mixed ? QualityFail
            : owner == "acceptance" ? Acceptance(true) : Pass;
        var run = await h.ExecuteAsync(RunState.ReviewFailed);

        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task == null).ToList();
        Assert.Equal(3, reviews.Count);
        var error = Assert.Single(reviews, r => r.Reviewer == "ui");
        Assert.Equal(ReviewStatus.Error, error.Status);
        Assert.Equal(mixed ? ReviewStatus.Fail : ReviewStatus.Pass,
            Assert.Single(reviews, r => r.Reviewer == "code-quality").Status);
        if (mixed)
            Assert.Equal(2, Assert.Single(reviews, r => r.Reviewer == "code-quality").Findings.Count);
        // Both attempts at an unreadable verdict precede the terminal error; it is not filtered out.
        Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "review:ui#1"));
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.NotNull(run.WorktreePath);
        Assert.NotNull(run.CommitSha);
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
    }

    [Fact]
    public async Task Advice_is_retained_without_creating_a_repair_or_dismissing_it()
    {
        const string advice = """{"summary":"Advice only","findings":[{"severity":"should","file":"a.cs","line":7,"problem":"Optional cleanup","fix":"Consider simplifying"}]}""";
        await using var h = new Harness();
        h.PanelResponse = (owner, _) => owner == "acceptance" ? Acceptance(true) : advice;
        var run = await h.ExecuteAsync(RunState.Succeeded);

        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Summary == "Advice only" && r.Findings.Count == 1);
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
    }

    [Fact]
    public async Task Store_without_atomic_capability_retains_manual_outcome_and_evidence()
    {
        await using var h = new Harness(repairCapability: false);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);

        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "code-quality" && r.Status == ReviewStatus.Fail);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Reviewer == "acceptance" && r.Status == ReviewStatus.Fail);
        Assert.NotNull(run.WorktreePath);
        Assert.NotNull(run.CommitSha);
        Assert.NotNull(run.FailureReason);
    }

    [Fact]
    public async Task Manual_partial_fix_dismissals_are_not_resurrected_by_later_automatic_repair()
    {
        await using var h = new Harness();
        // The first panel requires human action because acceptance exhausts unreadable retries.
        h.PanelResponse = (owner, call) => owner switch
        {
            "acceptance" => call <= 2 ? "unreadable" : Acceptance(true),
            "ui" => """{"summary":"UI feedback","findings":[{"severity":"must","problem":"Dismissed UI problem","fix":"UI fix"}]}""",
            "code-quality" => call == 1 ? QualityFail : call == 2
                ? """{"summary":"New feedback","findings":[{"severity":"must","problem":"New blocker","fix":"New fix"}]}""" : Pass,
            _ => Pass,
        };
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var originalReviews = await h.Store.ListReviewsAsync(run.Id);
        var quality = Assert.Single(originalReviews, r => r.Reviewer == "code-quality" && r.Round == 1);
        var ui = Assert.Single(originalReviews, r => r.Reviewer == "ui" && r.Round == 1);
        var acceptance = Assert.Single(originalReviews, r => r.Reviewer == "acceptance" && r.Round == 1);

        var queued = await h.Scheduler.FixAsync(run.Id, [$"{quality.Id}:0", $"{acceptance.Id}:error"], false, "Fix selected only");
        Assert.Equal(RunState.Queued, queued!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var decisions = await h.Store.ListReviewDecisionsAsync(run.Id);
        Assert.Equal(2, decisions.Count);
        var manual = Assert.Single(decisions, d => d.Round == 1);
        Assert.Contains($"{ui.Id}:0", manual.Dismissed);
        Assert.Contains($"{quality.Id}:1", manual.Dismissed);
        var automatic = Assert.Single(decisions, d => d.Round == 2);
        Assert.Equal(ReviewAction.SendBack, automatic.Action);
        Assert.Empty(automatic.Dismissed);
        var newQuality = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Reviewer == "code-quality");
        Assert.Equal([$"{newQuality.Id}:0"], automatic.Selected);
        var allocation = await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id);
        Assert.NotNull(allocation);
        Assert.Equal(2, allocation.Round);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 2);
        Assert.Contains("New blocker", repair.Description);
        Assert.DoesNotContain("Dismissed UI problem", repair.Description);
        Assert.DoesNotContain("Second problem", repair.Description);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage is "review:ui#2" or "review:ui#3");
        var retainedUi = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Id == ui.Id);
        Assert.Equal(ui.Summary, retainedUi.Summary);
        Assert.Equal(ui.Findings, retainedUi.Findings);
    }

    [Fact]
    public async Task Human_dismissed_unmet_criterion_is_not_selected_for_automatic_repair()
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, call) => owner switch
        {
            // Remain unmet even after repair: only the existing human dismissal can make
            // the final acceptance verdict pass, not an improved reviewer response.
            "acceptance" => Acceptance(false),
            "ui" => call <= 2 ? "unreadable" : Pass,
            "code-quality" => call <= 2 ? QualityFail : Pass,
            _ => Pass,
        };
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var quality = Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1);
        var error = Assert.Single(reviews, r => r.Status == ReviewStatus.Error);
        var acceptance = Assert.Single(reviews, r => r.Reviewer == "acceptance" && r.Round == 1);

        await h.Scheduler.FixAsync(run.Id, [$"{quality.Id}:0", $"{error.Id}:error"], false, "Dismiss criterion, fix code");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        var decisions = await h.Store.ListReviewDecisionsAsync(run.Id);
        Assert.Contains($"{acceptance.Id}:criterion:AC2", Assert.Single(decisions, d => d.Round == 1).Dismissed);
        var automatic = Assert.Single(decisions, d => d.Round == 2);
        Assert.Equal(ReviewAction.SendBack, automatic.Action);
        Assert.Equal(2, automatic.Selected.Count);
        var roundTwoQuality = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Reviewer == "code-quality");
        Assert.All(automatic.Selected, reference => Assert.StartsWith($"{roundTwoQuality.Id}:", reference));
        // Existing panel semantics read criterion dismissals from the latest send-back.
        // Automation must carry the human reference, but must not add a new dismissal
        // for the newly stored unmet verdict (or for any other item).
        Assert.Equal([$"{acceptance.Id}:criterion:AC2"], automatic.Dismissed);
        // The unmet result itself is retained, not rewritten to met by either human selection or automation.
        var roundTwoAcceptance = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Reviewer == "acceptance");
        Assert.False(Assert.Single(roundTwoAcceptance.Criteria).Met);
        Assert.Equal(ReviewStatus.Pass, roundTwoAcceptance.Status);
        var finalAcceptance = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 3 && r.Reviewer == "acceptance");
        Assert.False(Assert.Single(finalAcceptance.Criteria).Met);
        Assert.Equal(ReviewStatus.Pass, finalAcceptance.Status);
        Assert.Equal(2, (await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id))!.Round);
    }

    [Fact]
    public async Task Human_can_rerun_an_error_only_panel_without_a_fix_task()
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, call) => owner == "ui" && call <= 2 ? "unreadable"
            : owner == "acceptance" ? Acceptance(true) : Pass;
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Status == ReviewStatus.Error);

        Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(run.Id, [$"{error.Id}:error"], false, "Retry reviewer"))!.State);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);

        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal([$"{error.Id}:error"], decision.Selected);
        Assert.Empty(decision.Dismissed);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "implement");
        Assert.Single(executions, e => e.Stage == "review:ui#2");
        Assert.DoesNotContain(executions, e => e.Stage is "review:acceptance#2" or "review:code-quality#2");
    }

    [Fact]
    public async Task First_actionable_panel_at_last_round_cannot_allocate_automatic_repair()
    {
        await using var h = new Harness(maxRounds: 2);
        h.PanelResponse = (owner, call) => owner == "code-quality"
            ? call <= 2 ? "unreadable" : QualityFail
            : owner == "acceptance" ? Acceptance(true) : Pass;
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var error = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Status == ReviewStatus.Error);

        await h.Scheduler.FixAsync(run.Id, [$"{error.Id}:error"], false, null);
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.ReviewFailed, 2);

        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        Assert.Equal(2, reviews.Max(r => r.Round));
        Assert.Contains(reviews, r => r.Round == 2 && r.Status == ReviewStatus.Fail && r.Findings.Count == 2);
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
    }

    [Fact]
    public async Task Human_partial_fix_remains_available_after_automatic_budget_is_exhausted()
    {
        await using var h = new Harness(maxRounds: 5, persistent: true);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var quality = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Reviewer == "code-quality");

        await h.Scheduler.FixAsync(run.Id, [$"{quality.Id}:0"], false, "One more manual attempt");
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.ReviewFailed, 2);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(3, tasks.Count);
        Assert.Single(tasks, t => t.Title.StartsWith("Automatic", StringComparison.Ordinal));
        var manualTask = Assert.Single(tasks, t => t.FixRound == 2);
        Assert.Contains("First problem", manualTask.Description);
        Assert.DoesNotContain("Second problem", manualTask.Description);
        var decisions = await h.Store.ListReviewDecisionsAsync(run.Id);
        Assert.Equal(2, decisions.Count);
        Assert.Contains($"{quality.Id}:1", Assert.Single(decisions, d => d.Round == 2).Dismissed);
        Assert.DoesNotContain(decisions, d => d.Action == ReviewAction.Accept);
        Assert.Equal(3, (await h.Store.ListReviewsAsync(run.Id)).Max(r => r.Round));
        Assert.Equal(1, (await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id))!.Round);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(5, false)]
    [InlineData(5, true)]
    public async Task Human_can_explicitly_accept_or_stop_after_unavailable_or_exhausted_automation(int maxRounds, bool accept)
    {
        await using var h = new Harness(maxRounds: maxRounds, persistent: true);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var tasksBefore = await h.Store.ListTasksAsync(run.Id);
        var reviewsBefore = await h.Store.ListReviewsAsync(run.Id);
        var decisionsBefore = await h.Store.ListReviewDecisionsAsync(run.Id);
        if (maxRounds == 1)
        {
            await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.FixAsync(run.Id, [], true, null));
            Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        }

        if (accept)
        {
            Assert.Equal(RunState.Succeeded, (await h.Scheduler.AcceptAsync(run.Id, "Human accepts remaining findings"))!.State);
            var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id), d => d.Action == ReviewAction.Accept);
            Assert.Empty(decision.Selected);
            Assert.NotEmpty(decision.Dismissed);
            Assert.Equal("Human accepts remaining findings", decision.Note);
            Assert.Equal(maxRounds == 1 ? 1 : 2, decision.Round);
        }
        else
        {
            Assert.True(await h.Scheduler.StopAsync(run.Id));
            Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
            Assert.False(await h.Scheduler.StopAsync(run.Id));
            Assert.Equal(decisionsBefore.Count, (await h.Store.ListReviewDecisionsAsync(run.Id)).Count);
        }
        Assert.Equal(tasksBefore.Count, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(reviewsBefore.Count, (await h.Store.ListReviewsAsync(run.Id)).Count);
        Assert.NotNull((await h.Store.GetRunAsync(run.Id))!.WorktreePath);
        Assert.NotNull((await h.Store.GetRunAsync(run.Id))!.CommitSha);
    }

    [Fact]
    public async Task An_error_in_the_required_rereview_cannot_succeed()
    {
        await using var h = new Harness(secondPanelError: true);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Status == ReviewStatus.Error);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
    }
}
