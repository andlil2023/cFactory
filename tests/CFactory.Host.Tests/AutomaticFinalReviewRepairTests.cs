using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using ScriptedRunner = CFactory.Core.Tests.FakeAgentRunner;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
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

    internal sealed class AllocationBoundary(SqliteRunStore store) : FlakyRunStore(store), IAutomaticFinalReviewRepairStore, IPanelRepairAssignmentReader
    {
        private SqliteRunStore _store = store;
        public TaskCompletionSource Committed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<bool> TryAllocateAutomaticFinalReviewRepairAsync(long runId, int round, int maxReviewRounds,
            IReadOnlyList<string> selected, IReadOnlyList<TaskDraft> repairs, string note)
        {
            var allocated = await _store.TryAllocateAutomaticFinalReviewRepairAsync(runId, round, maxReviewRounds, selected, repairs, note);
            if (allocated) { Committed.TrySetResult(); await Release.Task; }
            return allocated;
        }
        public Task<AutomaticFinalReviewRepairAllocation?> GetAutomaticFinalReviewRepairAsync(long runId) => _store.GetAutomaticFinalReviewRepairAsync(runId);
        public Task<PanelRepairAssignment?> GetPanelRepairAssignmentAsync(long runId, int taskNumber) => _store.GetPanelRepairAssignmentAsync(runId, taskNumber);
        public Func<long, int, AttemptFeedback, Task>? AfterRejection { get; set; }
        public override async Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null)
        {
            await base.AddFeedbackAsync(runId, step, feedback, task);
            if (feedback.Reason == ReviewFeedback.Reason && task is int number && AfterRejection is { } observe)
                await observe(runId, number, feedback);
        }
        public void ReplaceStore(SqliteRunStore replacement) { _store = replacement; ReplaceInner(replacement); }
    }

    internal sealed class Harness : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "cf-auto-panel-" + Guid.NewGuid().ToString("N"));
        private CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        public string DatabasePath => Path.Combine(_root, "runs.db");
        public SqliteRunStore Store { get; private set; }
        public FlakyRunStore? FlakyStore { get; private set; }
        public FactoryConfig Config { get; private set; }
        public StartupObserver Observer { get; private set; } = new();
        private readonly bool _repairCapability;
        private readonly bool _holdAllocation;
        private readonly IWorkspaceProvider _provider;
        public AllocationBoundary? Boundary { get; private set; }
        public ScriptedRunner Runner { get; } = new() { AnswersInvestigation = false };
        public FakeWorkspaceProvider Workspaces { get; } = new();
        public FakeCommandRunner Commands { get; } = new();
        public RecordingNotifier Notifier { get; }
        public RunScheduler Scheduler { get; private set; }
        public Func<string, int, string>? PanelResponse { get; set; }

        public Harness(bool? enabled = true, int maxRounds = 5, bool persistent = false,
            string? repairFailure = null, bool secondPanelError = false, bool repairCapability = true,
            bool review = true, int maxActiveRuns = 1, int maxAttempts = 1, int maxReplans = 2,
            bool investigate = true, List<ReviewerConfig>? reviewers = null, List<string>? repoReviewers = null, bool holdAllocation = false, string? gitRepo = null,
            bool testSuite = false, IWorkspaceProvider? provider = null)
        {
            Directory.CreateDirectory(_root);
            _provider = provider ?? (testSuite ? new FinalVerificationSchedulerTests.CandidateWorkspace { Inner = Workspaces }
                : gitRepo is null ? Workspaces : new CFactory.Workspaces.GitWorkspaceProvider());
            // Two panel rounds plus a verification repair launch many Git processes.
            // Bound the whole run separately from startup, shutdown and fake-workspace tests.
            Notifier = new RecordingNotifier
            {
                WaitTimeout = _provider is CFactory.Workspaces.GitWorkspaceProvider
                    ? TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(30)
            };
            Store = new SqliteRunStore(Path.Combine(_root, "runs.db"), TimeProvider.System);
            var config = new FactoryConfig
            {
                MaxAttempts = maxAttempts, MaxReplans = maxReplans, MaxReviewRounds = maxRounds, MaxActiveRuns = maxActiveRuns,
                Repos = new() { ["r"] = new RepoConfig { Path = gitRepo ?? Path.Combine(_root, "repo"), Review = review, Investigate = investigate,
                    Reviewers = repoReviewers, FinalVerification = testSuite,
                    Verify = testSuite ? [new VerifyCommand { Name = "suite", Command = "dotnet", Args = ["test"] }]
                        : [new VerifyCommand { Name = "verify", Command = "check" }] } },
                Reviewers = reviewers ?? [new() { Name = "acceptance" }, new() { Name = "code-quality" }, new() { Name = "ui" }],
            };
            if (enabled is { } optIn) config = config with { AutoFinalReviewRepair = optIn };
            Config = config;
            _repairCapability = repairCapability;
            _holdAllocation = holdAllocation;
            Scheduler = CreateScheduler();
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
                {
                    success = !(Interlocked.Increment(ref implementationCalls) == 2 && repairFailure == "implement");
                    if (success && request.Tools != ToolProfile.WorktreeRead) response = PanelReply.Success(request);
                }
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

        private RunScheduler CreateScheduler()
        {
            // Delegation intentionally hides the optional atomic final-review repair capability.
            FlakyStore = _repairCapability ? null : new FlakyRunStore(Store);
            Boundary = _holdAllocation ? new AllocationBoundary(Store) : null;
            IRunStore schedulerStore = Boundary is { } boundary ? boundary : FlakyStore is { } flaky ? flaky : Store;
            var pipelines = new PipelineSelector(schedulerStore, _provider, Config, Path.Combine(_root, "trees"), Commands,
                new RulesLocation(Path.Combine(_root, "rules"), false));
            return new RunScheduler(schedulerStore, Runner, pipelines, _provider, Config, Notifier, _root,
                passRetryDelay: TimeSpan.Zero, grader: Observer);
        }

        public async Task WriteRuleAsync(string name, string content)
        {
            var directory = Path.Combine(_root, "rules");
            Directory.CreateDirectory(directory);
            await File.WriteAllTextAsync(Path.Combine(directory, name + ".md"), content);
        }

        public async Task<Run> BeginAsync(string? repo = "r")
        {
            await Store.InitializeAsync();
            var run = await Scheduler.SubmitAsync("text", "title", "PBI", repo);
            await StartLoopAsync();
            return run;
        }

        public async Task StartLoopAsync()
        {
            _loop = Scheduler.RunLoopAsync(_stop.Token);
            // Recovery is awaited before a test resumes a paused run or retries a failed run.
            await Observer.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task StopLoopAsync()
        {
            _stop.Cancel();
            await _loop.WaitAsync(TimeSpan.FromSeconds(10));
        }

        public async Task ReopenAsync(Func<FactoryConfig, FactoryConfig>? reconfigure = null)
        {
            await StopLoopAsync();
            if (reconfigure is not null) Config = reconfigure(Config);
            _stop.Dispose();
            _stop = new CancellationTokenSource();
            await Store.DisposeAsync();
            Store = new SqliteRunStore(Path.Combine(_root, "runs.db"), TimeProvider.System);
            await Store.InitializeAsync();
            Observer = new StartupObserver();
            Scheduler = CreateScheduler();
        }

        public async Task ReopenAtAllocationAsync()
        {
            var old = Store;
            Store = new SqliteRunStore(DatabasePath, TimeProvider.System);
            await Store.InitializeAsync();
            Boundary!.ReplaceStore(Store);
            await old.DisposeAsync();
        }

        public async Task<Run> ExecuteAsync(RunState expected)
        {
            var run = await BeginAsync();
            try { await Notifier.WaitForRunStateAsync(run.Id, expected); }
            catch (TimeoutException ex)
            {
                var last = Notifier.Executions.LastOrDefault(e => e.RunId == run.Id);
                throw new TimeoutException($"Run {run.Id} did not reach {expected} within {Notifier.WaitTimeout}. " +
                    $"Last run state: {Notifier.StatesOf(run.Id).LastOrDefault()}; last execution: {last?.Stage} {last?.State}.", ex);
            }
            return (await Store.GetRunAsync(run.Id))!;
        }

        // Unlike WaitForRunStateAsync, distinguish a new failure from a previous round's notification.
        public async Task WaitForStateOccurrenceAsync(long runId, RunState state, int occurrence)
        {
            using var timeout = new CancellationTokenSource(_provider is CFactory.Workspaces.GitWorkspaceProvider
                ? Notifier.WaitTimeout : TimeSpan.FromSeconds(10));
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

    internal sealed class StartupObserver : IBenchGrader
    {
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Run> Graded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Func<Run, CancellationToken, Task> OnGrade { get; set; } = (_, _) => Task.CompletedTask;
        public Task RecoverInterruptedAsync() { Recovered.TrySetResult(); return Task.CompletedTask; }
        public async Task GradeAsync(Run run, CancellationToken ct)
        {
            await OnGrade(run, ct);
            Graded.TrySetResult(run);
        }
    }

    private static AgentResult Limited => new(false, "usage limit reached", 0, 0, null, true);

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await condition()) await Task.Delay(10, timeout.Token);
    }

    private static bool IsPanel(AgentRequest request) => request.Role == "review"
        && request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);

    private static string? ImplementTaskDescription(string prompt)
    {
        var start = prompt.IndexOf("<task>", StringComparison.Ordinal);
        var end = prompt.IndexOf("</task>", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        using var task = JsonDocument.Parse(prompt[(start + "<task>".Length)..end]);
        return task.RootElement.GetProperty("description").GetString();
    }

    internal static async Task AssertNoRoutingAsync(Harness h, long runId)
    {
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(runId), e => e.Stage == ReviewerRoutingRound.Stage);
        Assert.DoesNotContain(h.Notifier.Outputs, o => o.RunId == runId && (o.Output.Kind == ReviewerRoutingRound.OutputKind
            || o.Output.Text.Contains(" routing:", StringComparison.Ordinal)));
    }

    private static async Task AssertNoAssignmentsAsync(Harness h, long runId)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM panel_repair_assignments WHERE run_id = $run";
        command.Parameters.AddWithValue("$run", runId);
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
    }

    private static void AssertNoHosting(Harness h, Run run)
    {
        // These pipelines have only the configured verification command, never hosting commands.
        Assert.All(h.Commands.CommandLines, line => Assert.Equal("check", line));
        Assert.Null(run.PullRequestId);
        Assert.Null(run.PullRequestUrl);
        Assert.Empty(h.Workspaces.Removed);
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
        await AssertNoAssignmentsAsync(h, run.Id);
    }

    [Fact]
    public async Task Criterion_only_automatic_repair_persists_context_without_findings()
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, round) => owner == "acceptance" ? Acceptance(round > 1) : Pass;
        var run = await h.ExecuteAsync(RunState.Succeeded);
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var review = Assert.Single(await reopened.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "acceptance");
        var reference = $"{review.Id}:criterion:{Assert.Single(review.Criteria).Id}";
        var decision = Assert.Single(await reopened.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(new[] { reference }, decision.Selected);
        var repair = Assert.Single(await reopened.ListTasksAsync(run.Id), t => t.FixRound == 1);
        var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.Empty(assignment.Findings);
        Assert.Equal(new[] { reference }, assignment.CriterionContext);
    }

    [Fact]
    public async Task Structured_equivalent_reports_share_owner_but_other_trigger_does_not()
    {
        await using var h = new Harness();
        h.PanelResponse = (owner, round) =>
        {
            if (round > 1) return owner == "acceptance" ? Acceptance(true) : Pass;
            var findings = new List<object>
            {
                new { severity = "must", file = "callback.cs", line = 7, problem = $"Problem {owner}",
                    fix = $"Fix {owner}\nDecision rule: Rule {owner}\nCase: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit; detail {owner}" }
            };
            if (owner == "ui") findings.Add(new { severity = "must", file = "callback.cs", line = 7, problem = "Independent trigger",
                fix = "Fix independent\nDecision rule: Rule ui\nCase: final callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: independent" });
            if (owner == "code-quality") findings.Add(new { severity = "should", file = "callback.cs", line = 7, problem = "Advice marker",
                fix = "Advice fix\nDecision rule: advice\nCase: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit" });
            return JsonSerializer.Serialize(new { summary = $"Feedback {owner}", findings,
                criteria = owner == "acceptance" ? new[] { new { id = "AC2", met = false, reason = "Missing evidence" } } : null });
        };
        var run = await h.ExecuteAsync(RunState.Succeeded);
        var panelCalls = h.Runner.Calls.Where(c => IsPanel(c.Request)).ToList();
        Assert.NotEmpty(panelCalls);
        Assert.All(panelCalls, c => Assert.Contains("Proof: Proof target: <test or concrete observation target>; Proof boundary: <when or where observed>", c.Request.Prompt));
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Round == 1).ToList();
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).ToList();
        Assert.Equal(2, repairs.Count);
        var combined = Assert.Single(repairs, t => t.Description.Contains("Problem acceptance") && t.Description.Contains("Problem code-quality"));
        var independent = Assert.Single(repairs, t => t.Description.Contains("Independent trigger"));
        foreach (var owner in new[] { "acceptance", "code-quality", "ui" })
        {
            var review = Assert.Single(reviews, r => r.Reviewer == owner);
            var reference = $"{review.Id}:0";
            Assert.Contains(reference, decision.Selected);
            Assert.Contains($"- {reference}: [{owner}] callback.cs:7 Problem {owner}{Environment.NewLine}Fix {owner}\nDecision rule: Rule {owner}\nCase: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit; detail {owner}", combined.Description);
            Assert.DoesNotContain($"- {reference}:", independent.Description);
        }
        var ui = Assert.Single(reviews, r => r.Reviewer == "ui");
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var acceptanceReview = Assert.Single(reviews, r => r.Reviewer == "acceptance");
        var context = $"{acceptanceReview.Id}:criterion:{Assert.Single(acceptanceReview.Criteria).Id}";
        var sharedAssignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, combined.Number));
        Assert.Equal(reviews.Select(r => $"{r.Id}:0").OrderBy(x => x), sharedAssignment.Findings.OrderBy(x => x));
        Assert.Equal(new[] { context }, sharedAssignment.CriterionContext);
        var independentAssignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, independent.Number));
        Assert.Equal(new[] { $"{ui.Id}:1" }, independentAssignment.Findings);
        Assert.Equal(new[] { context }, independentAssignment.CriterionContext);
        Assert.Equal("Independent trigger", ui.Findings[1].Problem);
        Assert.Equal("callback.cs", ui.Findings[1].File);
        Assert.Equal(7, ui.Findings[1].Line);
        Assert.Equal("Fix independent\nDecision rule: Rule ui\nCase: final callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: independent", ui.Findings[1].Fix);
        Assert.Contains($"- {ui.Id}:1: [ui] callback.cs:7 Independent trigger{Environment.NewLine}{ui.Findings[1].Fix}", independent.Description);
        Assert.Contains($"- {ui.Id}:1:", independent.Description);
        Assert.DoesNotContain($"- {ui.Id}:1:", combined.Description);
        Assert.All(repairs, t => Assert.Contains("Missing evidence", t.Description));
        var owned = repairs.SelectMany(t => System.Text.RegularExpressions.Regex.Matches(
            t.Description.Split("## Unmet criteria")[0], @"(?m)^- (\d+:\d+):")
            .Select(m => m.Groups[1].Value)).OrderBy(x => x).ToArray();
        var selectedFindings = decision.Selected.Where(s => !s.Contains(":criterion:")).OrderBy(x => x).ToArray();
        Assert.Equal(selectedFindings, owned);
        Assert.Equal(4, owned.Length);
        Assert.Empty(decision.Dismissed);
        var quality = Assert.Single(reviews, r => r.Reviewer == "code-quality");
        Assert.Equal("Advice marker", quality.Findings[1].Problem);
        var adviceReference = $"{quality.Id}:1";
        Assert.DoesNotContain(adviceReference, decision.Selected);
        Assert.DoesNotContain(adviceReference, decision.Dismissed);
        Assert.All(repairs, t =>
        {
            Assert.DoesNotContain($"- {adviceReference}:", t.Description);
            Assert.DoesNotContain("Advice marker", t.Description);
        });
        Assert.All(h.Runner.Calls.Where(c => c.Request.Role == "implement"), c =>
        {
            var description = ImplementTaskDescription(c.Request.Prompt)!;
            Assert.DoesNotContain($"- {adviceReference}:", description);
            Assert.DoesNotContain("Advice marker", description);
        });
        foreach (var review in reviews)
        {
            Assert.Equal(review.Reviewer == "acceptance" ? 1 : 2, review.Findings.Count);
            var finding = review.Findings[0];
            Assert.Equal($"Problem {review.Reviewer}", finding.Problem);
            Assert.Equal("callback.cs", finding.File);
            Assert.Equal(7, finding.Line);
            Assert.Equal($"Fix {review.Reviewer}\nDecision rule: Rule {review.Reviewer}\nCase: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit; detail {review.Reviewer}", finding.Fix);
        }
        var orderedItems = decision.Selected.Where(s => !s.Contains(":criterion:")).Select(s =>
        {
            var parsed = ReviewItemRef.Parse(s)!;
            var review = reviews.Single(r => r.Id == parsed.ReviewId);
            var finding = review.Findings[parsed.Index!.Value];
            return new FinalReviewRepairChecklist.Item(s, $"[{review.Reviewer}] {finding.File}:{finding.Line} {finding.Problem}", finding.Fix);
        }).ToList();
        var criterion = Assert.Single(reviews.Single(r => r.Reviewer == "acceptance").Criteria);
        var criterionRef = decision.Selected.Single(s => s.Contains(":criterion:"));
        orderedItems.Add(new FinalReviewRepairChecklist.Item(criterionRef,
            "[acceptance] criterion AC2 is not met", criterion.Reason, criterion.Evidence));
        var replay1 = AutomaticFinalReviewRepair.BuildTasks(1, orderedItems, reviews, null, []);
        var replay2 = AutomaticFinalReviewRepair.BuildTasks(1, orderedItems, reviews, null, []);
        Assert.Equal(replay1.Select(t => t.Description), replay2.Select(t => t.Description));
        Assert.Equal(repairs.Select(t => t.Description.Split("\n\n## Repair checklist")[0]),
            replay1.Select(t => t.Description.Split("\n\n## Repair checklist")[0]));
        foreach (var repair in repairs)
        {
            var prompt = Assert.Single(h.Runner.Calls.Where(c => c.Request.Role == "implement"),
                c => ImplementTaskDescription(c.Request.Prompt) == repair.Description);
            Assert.Equal(repair.Description, ImplementTaskDescription(prompt.Request.Prompt));
        }
    }

    // A short leading identifier keeps xUnit's truncated theory display names distinct in TRX evidence.
    [Theory]
    [InlineData(1, "Case: callback; Expected: notify; Proof target: test; Proof boundary: before", "Case: callback; Expected: defer; Proof target: test; Proof boundary: before")]
    [InlineData(2, "Case: callback; Expected: notify; Proof target: test; Proof boundary: before", "Case: callback; Expected: notify; Proof target: test; Proof boundary: after")]
    [InlineData(3, "Case: callback; Expected: notify; Proof target: test; Proof boundary: before", "Case: callback; Expected: notify; Proof target: test")]
    [InlineData(4, "Case: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit", "Case: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit\nProof: Proof boundary: after commit")]
    [InlineData(5, "Case: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit", "Case: provisional callback\nExpected: defer notification\nProof: Proof: Proof target: callback test; Proof boundary: before commit")]
    [InlineData(6, "Case: provisional callback; Expected: defer notification; Proof: Proof target: callback test; Proof boundary: before commit", "Case: provisional callback; Expected: defer notification; Proof: Proof: Proof target: callback test; Proof boundary: before commit")]
    [InlineData(7, "Case: provisional callback\nExpected: defer notification\nProof: Proof target: callback test; Proof boundary: before commit", "Case: provisional callback\nProof: Proof target: callback test; Proof boundary: before commit\nProof: Expected: defer notification")]
    [InlineData(8, "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail", "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail; Expected: notify immediately")]
    [InlineData(9, "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail", "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail; Case: final callback")]
    [InlineData(10, "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail", "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: Expected: notify immediately")]
    [InlineData(11, "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail", "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: Case: final callback")]
    [InlineData(12, "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: assertion detail", "Case: provisional callback; Expected: defer notification; Proof target: callback test; Proof boundary: before commit; Proof: Proof boundary: after commit")]
    [InlineData(13, "Case: provisional callback\nExpected: defer notification\nProof: CallbackTest asserts notifications.Count == 0 before commit", "Case: provisional callback\nExpected: defer notification\nProof: CallbackTest asserts notifications.Count == 0 before commit")]
    [InlineData(14, "Case: raw input \"a b\"; Expected: notify; Proof target: test; Proof boundary: before", "Case: raw input \"a  b\"; Expected: notify; Proof target: test; Proof boundary: before")]
    [InlineData(15, "Case: callback; Expected: notify; Proof target: test; Proof boundary: before\nCase: callback; Expected: defer; Proof target: test; Proof boundary: before", "Case: callback; Expected: notify; Proof target: test; Proof boundary: before\nCase: callback; Expected: defer; Proof target: test; Proof boundary: before")]
    public void Uncertain_or_different_evidence_has_separate_owners(int caseId, string first, string second)
    {
        Assert.InRange(caseId, 1, 15);
        const string criterion = "8:criterion:AC2";
        var repairs = AutomaticFinalReviewRepair.BuildTasks(1, [
            new("7:0", "[code-quality] same.cs:1 first", "Decision rule: same\n" + first),
            new("7:1", "[code-quality] same.cs:1 second", "Decision rule: " + (second.Contains("Proof: Expected:") ? "other wording" : "same") + "\n" + second),
            new(criterion, "[acceptance] criterion AC2 is not met", "Missing evidence")
        ], [], null, []);
        Assert.Equal(2, repairs.Count);
        for (var i = 0; i < 2; i++)
        {
            var repair = Assert.Single(repairs, t => t.Description.Contains($"- 7:{i}:"));
            Assert.DoesNotContain($"- 7:{1 - i}:", repair.Description);
            var assignment = Assert.IsType<PanelRepairAssignment>(repair.PanelAssignment);
            Assert.Equal(new[] { $"7:{i}" }, assignment.Findings);
            Assert.Equal(new[] { criterion }, assignment.CriterionContext);
        }
    }

    // Exercise dispatch, allocation and SQLite reopen once; the matrix above covers the evidence variations.
    [Fact]
    public async Task Separate_repair_owners_and_shared_criterion_survive_reopen()
    {
        const string first = "Case: callback; Expected: notify; Proof target: test; Proof boundary: before";
        const string second = "Case: callback; Expected: defer; Proof target: test; Proof boundary: before";
        await using var h = new Harness();
        h.PanelResponse = (owner, round) => round > 1 ? (owner == "acceptance" ? Acceptance(true) : Pass)
            : owner == "code-quality" ? JsonSerializer.Serialize(new { summary = "controls", findings = new[] {
                new { severity = "must", file = "same.cs", line = 1, problem = "first", fix = "Decision rule: same\n" + first },
                new { severity = "must", file = "same.cs", line = 1, problem = "second", fix = "Decision rule: same\n" + second } } })
            : owner == "acceptance" ? Acceptance(false) : Pass;
        var run = await h.ExecuteAsync(RunState.Succeeded);
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "code-quality");
        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).ToList();
        Assert.Equal(2, repairs.Count);
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var acceptance = Assert.Single(await reopened.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "acceptance");
        for (var i = 0; i < 2; i++)
        {
            var repair = Assert.Single(repairs, t => t.Description.Contains($"- {review.Id}:{i}:") && !t.Description.Contains($"- {review.Id}:{1 - i}:"));
            var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
            Assert.Equal(new[] { $"{review.Id}:{i}" }, assignment.Findings);
            Assert.Equal(new[] { $"{acceptance.Id}:criterion:{Assert.Single(acceptance.Criteria).Id}" }, assignment.CriterionContext);
        }
    }

    [Fact]
    public async Task Automatic_repair_carries_replay_cases_into_task_and_implement_request()
    {
        var cases = new[]
        {
            "Case: unique rejection then approval without citation; Expected: link rejection; Proof: Older_feedback_prefers_the_only_rejection_over_a_later_approval",
            "Case: two rejections without citation; Expected: retain details without link, never pick latest; Proof: Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details",
            "Case: two rejections with valid citation; Expected: link cited rejection; Proof: Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details",
            "Case: missing structured citation with another rejection; Expected: retain details without link or fallback; Proof: Missing_cited_execution_preserves_details",
            "Case: approval only, matching pair or cited approval; Expected: retain details without link in both cases; Proof: Approval_for_same_pair_does_not_replace_rejection_details",
            "Case: checklist-like legacy prose with one rejection; Expected: link rejection; Proof: Legacy_prose_starting_with_checklist_token_links_to_only_rejection"
        };
        await using var h = new Harness();
        h.PanelResponse = (owner, round) => round > 1 ? (owner == "acceptance" ? Acceptance(true) : Pass)
            : owner == "code-quality" ? JsonSerializer.Serialize(new { summary = "Replay feedback", findings = cases.Select((c, i) => new {
                severity = "must", file = "a.cs", line = i + 1, problem = $"Replay {i}", fix = "Decision rule: Resolve rejection feedback\n" + c }) })
            : owner == "acceptance" ? Acceptance(false) : Pass;
        var run = await h.ExecuteAsync(RunState.Succeeded);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "code-quality");
        var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).OrderBy(t => t.Number).ToList();
        Assert.Equal(cases.Length, repairs.Count);
        var prompts = h.Runner.Calls.Where(c => c.Request.Role == "implement").Select(c => c.Request.Prompt).ToList();
        Assert.Equal(7, decision.Selected.Count);
        Assert.Empty(decision.Dismissed);
        var acceptance = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "acceptance");
        var criterionRef = $"{acceptance.Id}:criterion:AC2";
        Assert.Contains(criterionRef, decision.Selected);
        Assert.All(repairs, repair => Assert.Contains("Replay feedback", repair.Description));
        Assert.All(repairs, repair => Assert.Contains("Check: test", repair.Description));
        for (var i = 0; i < cases.Length; i++)
            Assert.Contains($"{review.Id}:{i}", decision.Selected);

        for (var i = 0; i < cases.Length; i++)
        {
            var repair = repairs[i];
            var prompt = Assert.Single(prompts, p => ImplementTaskDescription(p) == repair.Description);
            var promptDescription = ImplementTaskDescription(prompt);
            Assert.Equal(repair.Description, promptDescription);
            foreach (var description in new[] { repair.Description, promptDescription! })
            {
                Assert.Contains($"- {review.Id}:{i}: [code-quality] a.cs:{i + 1} Replay {i}{Environment.NewLine}Decision rule: Resolve rejection feedback\n{cases[i]}", description);
                Assert.Contains(criterionRef, description);
                Assert.Contains("Missing evidence", description);
                Assert.Contains("How: Exercise the repaired path", description);
            }
        }
        var rereviews = h.Runner.Calls.Where(c => c.Request.Prompt.Contains("<repair_material>", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, rereviews.Count);
        foreach (var call in rereviews)
        {
            var frame = call.Request.Prompt;
            var start = frame.IndexOf("<repair_material>", StringComparison.Ordinal) + "<repair_material>".Length;
            var end = frame.IndexOf("</repair_material>", StringComparison.Ordinal);
            using var material = JsonDocument.Parse(frame[start..end]);
            var carried = material.RootElement.EnumerateArray().ToList();
            Assert.Equal(repairs.Count, carried.Count);
            foreach (var repair in repairs)
            {
                var entry = Assert.Single(carried, c => c.GetProperty("description").GetString() == repair.Description);
                Assert.Contains(entry.GetProperty("taskReviews").EnumerateArray(), r => r.GetProperty("Approved").GetBoolean());
            }
            Assert.Contains("original ID, resolved or unresolved disposition", frame);
        }
        Assert.Equal(1 + cases.Length, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.NotNull(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
    }

    [Theory]
    [InlineData(false, "none")]
    [InlineData(true, "none")]
    [InlineData(false, "must")]
    [InlineData(true, "must")]
    [InlineData(false, "criterion")]
    [InlineData(true, "criterion")]
    [InlineData(false, "mixed")]
    [InlineData(true, "mixed")]
    public async Task Rereview_saves_individual_dispositions_without_waiving_new_blockers(bool automatic, string outcome)
    {
        await using var h = new Harness(enabled: automatic);
        h.PanelResponse = (owner, _) => owner == "code-quality" ? QualityFail : owner == "acceptance" ? Acceptance(true) : Pass;
        var handler = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var prompt = call.Request.Prompt;
            if (!prompt.Contains("<repair_material>", StringComparison.Ordinal)) return await handler(call, index, ct);
            var currentRun = Assert.Single(await h.Store.ListRunsAsync());
            var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(currentRun.Id));
            var ids = decision.Selected;
            Assert.Equal(2, ids.Count);
            var summary = $"{ids[0]} resolved: first case proved by repaired branch test; " +
                $"{ids[1]} {(outcome == "mixed" ? "unresolved: second case still fails" : "resolved: second case proved by branch inspection")}";
            var acceptance = prompt.Contains("You are the acceptance reviewer", StringComparison.Ordinal);
            var findings = !acceptance && outcome is "must" or "mixed"
                ? new[] { new { severity = "must", file = "a.cs", line = 9, problem = outcome == "mixed" ? "Second case still fails" : "New concrete failure", fix = "Correct failing branch" } }
                : [];
            var response = acceptance
                ? JsonSerializer.Serialize(new { summary, findings, criteria = new[] { new { id = "AC2", met = outcome != "criterion", reason = outcome == "criterion" ? "New missing required evidence" : "proved" } } })
                : JsonSerializer.Serialize(new { summary, findings });
            return new AgentResult(true, null, 4, 2, response);
        };
        var run = await h.BeginAsync();
        if (!automatic)
        {
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
            await h.Scheduler.FixAsync(run.Id, [], true, "check both cases");
        }
        var expected = outcome == "none" ? RunState.Succeeded : RunState.ReviewFailed;
        if (!automatic && expected == RunState.ReviewFailed)
            await h.WaitForStateOccurrenceAsync(run.Id, expected, 2);
        else await h.Notifier.WaitForRunStateAsync(run.Id, expected);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var saved = Assert.Single(reviews, r => r.Round == 2 && r.Reviewer == "code-quality");
        Assert.Contains($"{decision.Selected[0]} resolved: first case proved", saved.Summary);
        Assert.Contains($"{decision.Selected[1]} {(outcome == "mixed" ? "unresolved" : "resolved")}", saved.Summary);
        Assert.Equal(outcome is "must" or "mixed" ? ReviewStatus.Fail : ReviewStatus.Pass, saved.Status);
        if (outcome == "criterion")
            Assert.Equal(ReviewStatus.Fail, Assert.Single(reviews, r => r.Round == 2 && r.Reviewer == "acceptance").Status);
        Assert.Equal(2, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(2, reviews.Max(r => r.Round));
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
        var verifyRepairs = failure == "verify" ? new FactoryConfig().MaxVerifyRepairs : 0;
        Assert.Equal(verifyRepairs,
            (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "implement-repair"));
        Assert.Equal((failure == "implement" ? 1 : 2) + verifyRepairs, h.Commands.Requests.Count);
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
        await AssertNoAssignmentsAsync(h, run.Id);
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
        await AssertNoAssignmentsAsync(h, run.Id);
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
        await AssertNoAssignmentsAsync(h, run.Id);
    }

    // Hold a reviewer in the second panel so the human send-back is durable but the
    // subsequent automatic allocation cannot yet run. Compare serialized records to
    // include every persisted field, including collections on reviews and decisions.
    private static async Task<(string Reviews, string Decision, string Interventions)> SnapshotHumanHistoryAsync(
        Harness h, long runId, string[] selected, string note)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = h.Runner.Handler!;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (IsPanel(call.Request) && call.Request.Prompt.Contains("You are the code-quality reviewer", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return await answer(call, index, ct);
        };
        try
        {
            Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(runId, selected, false, note))!.State);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(runId));
            var reviews = (await h.Store.ListReviewsAsync(runId)).Where(r => r.Round == 1 && r.Task == null).ToArray();
            Assert.Equal(3, reviews.Length);
            var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(runId));
            Assert.Equal(ReviewAction.SendBack, decision.Action);
            return (JsonSerializer.Serialize(reviews), JsonSerializer.Serialize(decision),
                JsonSerializer.Serialize(await h.Store.ListInterventionsAsync(runId)));
        }
        finally { release.TrySetResult(); }
    }

    private static async Task AssertHumanHistoryUnchangedAsync(SqliteRunStore store, long runId,
        (string Reviews, string Decision, string Interventions) before)
    {
        Assert.Equal(before.Reviews, JsonSerializer.Serialize(
            (await store.ListReviewsAsync(runId)).Where(r => r.Round == 1 && r.Task == null).ToArray()));
        var decisions = await store.ListReviewDecisionsAsync(runId);
        Assert.Equal(2, decisions.Count);
        Assert.Equal(before.Decision, JsonSerializer.Serialize(Assert.Single(decisions, d => d.Round == 1)));
        var automatic = Assert.Single(decisions, d => d.Round == 2);
        Assert.Equal(ReviewAction.SendBack, automatic.Action);
        Assert.Equal(before.Interventions, JsonSerializer.Serialize(await store.ListInterventionsAsync(runId)));
    }

    private static async Task<Dictionary<long, string>> SnapshotDecisionRowsAsync(string databasePath, long runId)
    {
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM review_decisions WHERE run_id = $run ORDER BY id";
        command.Parameters.AddWithValue("$run", runId);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new Dictionary<long, string>();
        while (await reader.ReadAsync())
        {
            var values = new object[reader.FieldCount];
            reader.GetValues(values);
            rows.Add(reader.GetInt64(0), JsonSerializer.Serialize(values));
        }
        return rows;
    }

    private static void AssertRequestEvidence(string prompt, IEnumerable<(Review Review, int Index)> findings, IEnumerable<Review> criteria)
    {
        const string marker = "Panel repair source evidence (JSON).";
        var start = prompt.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        var jsonStart = prompt.IndexOf('\n', start) + 1;
        var jsonEnd = prompt.IndexOf('\n', jsonStart);
        using var document = JsonDocument.Parse(prompt[jsonStart..jsonEnd]);
        var root = document.RootElement;
        var expectedFindings = findings.Select(x => new { Reference = $"{x.Review.Id}:{x.Index}", x.Review.Reviewer, Finding = x.Review.Findings[x.Index] }).ToArray();
        var expectedCriteria = criteria.SelectMany(r => r.Criteria.Where(c => !c.Met).Select(c => new { Reference = $"{r.Id}:criterion:{c.Id}", r.Reviewer, Criterion = c })).ToArray();
        Assert.Equal(JsonSerializer.Serialize(expectedFindings), root.GetProperty("AssignedFindings").GetRawText());
        Assert.Equal(JsonSerializer.Serialize(expectedCriteria), root.GetProperty("CriterionContext").GetRawText());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Automatic_first_reopened_dispatch_preserves_existing_panel_history(bool criterionOnly)
    {
        await using var h = new Harness(holdAllocation: true);
        h.PanelResponse = (owner, call) => owner switch
        {
            "acceptance" => call > 1 ? Acceptance(true) : """{"summary":"Acceptance feedback","criteria":[{"id":"AC2","met":false,"reason":"Missing evidence","evidence":[{"file":"tests/repair.cs","line":12,"note":"original criterion proof"}]}],"findings":[]}""",
            "code-quality" => call == 1 && !criterionOnly ? """{"summary":"Quality feedback","findings":[{"severity":"must","file":"a.cs","line":7,"problem":"First problem","fix":"First fix; proof: first trace"}]}""" : Pass,
            _ => Pass,
        };
        var run = await h.BeginAsync();
        try
        {
            await h.Boundary!.Committed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == repair.Number && e.Stage == "implement");
            var callsBefore = h.Runner.Calls.Count(c => c.Request.Role == "implement");
            var reviews = await h.Store.ListReviewsAsync(run.Id);
            var acceptance = Assert.Single(reviews, r => r.Reviewer == "acceptance" && r.Round == 1);
            Assert.Equal(new CriterionEvidence("tests/repair.cs", 12, "original criterion proof"), Assert.Single(Assert.Single(acceptance.Criteria).Evidence));
            if (!criterionOnly)
                Assert.Equal("First fix; proof: first trace", Assert.Single(Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1).Findings).Fix);
            var reviewsBefore = reviews.ToDictionary(r => r.Id, r => JsonSerializer.Serialize(r));
            var decisionsBefore = await SnapshotDecisionRowsAsync(h.DatabasePath, run.Id);
            Assert.Single(decisionsBefore);
            await h.ReopenAtAllocationAsync();
            h.Boundary.Release.TrySetResult();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            var calls = h.Runner.Calls.Where(c => c.Request.Role == "implement").ToArray();
            Assert.Equal(callsBefore + 1, calls.Length);
            Assert.Equal(repair.Description, ImplementTaskDescription(calls[^1].Request.Prompt));
            var quality = Assert.Single(reviews, r => r.Reviewer == "code-quality" && r.Round == 1);
            AssertRequestEvidence(calls[^1].Request.Prompt, criterionOnly ? [] : [(quality, 0)], [acceptance]);
            Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == repair.Number && e.Stage == "implement");
            await h.ReopenAsync();
            var after = await h.Store.ListReviewsAsync(run.Id);
            Assert.Contains(after, r => r.Round > 1 && r.Task == null);
            foreach (var (id, value) in reviewsBefore)
                Assert.Equal(value, JsonSerializer.Serialize(Assert.Single(after, r => r.Id == id)));
            var decisionsAfter = await SnapshotDecisionRowsAsync(h.DatabasePath, run.Id);
            foreach (var (id, value) in decisionsBefore)
            {
                Assert.True(decisionsAfter.TryGetValue(id, out var retained));
                Assert.Equal(value, retained);
            }
        }
        finally { h.Boundary?.Release.TrySetResult(); }
    }

    [Fact]
    public async Task Reopened_automatic_requests_contain_each_group_member_and_only_its_owner()
    {
        await using var h = new Harness(holdAllocation: true);
        h.PanelResponse = (owner, call) =>
        {
            if (owner == "acceptance") return Acceptance(true);
            if (owner != "code-quality" || call > 1) return Pass;
            var findings = new List<object>();
            for (var i = 0; i < 8; i++)
            {
                if (i == 3) findings.Add(new { severity = "should", file = "advice.cs", line = 1, problem = "Advice", fix = "No obligation" });
                findings.Add(new { severity = "must", file = $"file{i}.cs", line = i + 1, problem = $"Problem {i}", fix = $"Fix {i}\nProof: distinct trace {i}\nsecond proof line {i}" });
            }
            findings.Add(new { severity = "must", file = "sibling.cs", line = 44, problem = "Sibling", fix = "Fix sibling\nDecision rule: Separate rule\nCase: sibling; Expected: corrected; Proof target: sibling test; Proof boundary: before commit" });
            return JsonSerializer.Serialize(new { summary = "Feedback", findings });
        };
        var run = await h.BeginAsync();
        try
        {
            await h.Boundary!.Committed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var repairs = (await h.Store.ListTasksAsync(run.Id)).Where(t => t.FixRound == 1).ToArray();
            Assert.Equal(2, repairs.Length);
            var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 1 && r.Reviewer == "code-quality");
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => repairs.Any(t => t.Number == e.Task) && e.Stage == "implement");
            await h.ReopenAtAllocationAsync();
            h.Boundary.Release.TrySetResult();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            var calls = h.Runner.Calls.Where(c => c.Request.Role == "implement").ToArray();
            var group = Assert.Single(repairs, t => t.Description.Contains("Problem 0"));
            var sibling = Assert.Single(repairs, t => t.Description.Contains("Sibling"));
            var groupCall = Assert.Single(calls, c => ImplementTaskDescription(c.Request.Prompt) == group.Description);
            var siblingCall = Assert.Single(calls, c => ImplementTaskDescription(c.Request.Prompt) == sibling.Description);
            AssertRequestEvidence(groupCall.Request.Prompt, new[] { 0, 1, 2, 4, 5, 6, 7, 8 }.Select(i => (review, i)), []);
            AssertRequestEvidence(siblingCall.Request.Prompt, [(review, 9)], []);
        }
        finally { h.Boundary?.Release.TrySetResult(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Manual_first_reopened_dispatch_preserves_existing_panel_history(bool criterionOnly)
    {
        await using var h = new Harness(enabled: false);
        h.PanelResponse = (owner, call) => owner switch
        {
            "acceptance" => call > 1 ? Acceptance(true) : """{"summary":"Acceptance feedback","criteria":[{"id":"AC2","met":false,"reason":"Missing evidence","evidence":[{"file":"tests/repair.cs","line":12,"note":"original criterion proof"}]}],"findings":[]}""",
            "code-quality" => call == 1 ? """{"summary":"Quality feedback","findings":[{"severity":"must","file":"a.cs","line":7,"problem":"First problem","fix":"First fix; proof: first trace"},{"severity":"must","file":"b.cs","line":9,"problem":"Second problem","fix":"Second fix; proof: second trace"},{"severity":"should","file":"advice.cs","problem":"Advice","fix":"Not assigned"}]}""" : Pass,
            _ => Pass,
        };
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        await h.StopLoopAsync();
        var source = await h.Store.ListReviewsAsync(run.Id);
        var acceptance = Assert.Single(source, r => r.Reviewer == "acceptance" && r.Round == 1);
        var quality = Assert.Single(source, r => r.Reviewer == "code-quality" && r.Round == 1);
        Assert.Equal(new CriterionEvidence("tests/repair.cs", 12, "original criterion proof"), Assert.Single(Assert.Single(acceptance.Criteria).Evidence));
        Assert.Equal("First fix; proof: first trace", quality.Findings[0].Fix);
        Assert.Equal("Second fix; proof: second trace", quality.Findings[1].Fix);
        var selected = new List<string> { $"{acceptance.Id}:criterion:AC2" };
        if (!criterionOnly) selected.Add($"{quality.Id}:1");
        Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(run.Id, selected, false, $"Please fix {quality.Id}:0"))!.State);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Contains($"{quality.Id}:0", decision.Dismissed);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == repair.Number && e.Stage == "implement");
        var callsBefore = h.Runner.Calls.Count(c => c.Request.Role == "implement");
        var reviewsBefore = (await h.Store.ListReviewsAsync(run.Id)).ToDictionary(r => r.Id, r => JsonSerializer.Serialize(r));
        var decisionsBefore = await SnapshotDecisionRowsAsync(h.DatabasePath, run.Id);

        await h.ReopenAsync();
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var implementCalls = h.Runner.Calls.Where(c => c.Request.Role == "implement").ToArray();
        Assert.Equal(callsBefore + 1, implementCalls.Length);
        Assert.Equal(repair.Description, ImplementTaskDescription(implementCalls[^1].Request.Prompt));
        AssertRequestEvidence(implementCalls[^1].Request.Prompt, criterionOnly ? [] : [(quality, 1)], [acceptance]);
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == repair.Number && e.Stage == "implement");
        await h.ReopenAsync();
        var afterReviews = await h.Store.ListReviewsAsync(run.Id);
        Assert.Contains(afterReviews, r => r.Round > 1 && r.Task == null);
        foreach (var (id, value) in reviewsBefore)
            Assert.Equal(value, JsonSerializer.Serialize(Assert.Single(afterReviews, r => r.Id == id)));
        var afterDecisions = await SnapshotDecisionRowsAsync(h.DatabasePath, run.Id);
        foreach (var (id, value) in decisionsBefore)
        {
            Assert.True(afterDecisions.TryGetValue(id, out var retained));
            Assert.Equal(value, retained);
        }
    }

    [Theory]
    [InlineData(true, "accepted")]
    [InlineData(true, "verify")]
    [InlineData(true, "review")]
    [InlineData(false, "accepted")]
    [InlineData(false, "verify")]
    [InlineData(false, "review")]
    public async Task Reopened_criterion_only_repair_requires_checks_and_independent_judgment(bool automatic, string outcome)
    {
        await using var h = new Harness(enabled: automatic, holdAllocation: automatic,
            repairFailure: outcome == "accepted" ? null : outcome);
        h.PanelResponse = (owner, call) => owner == "acceptance" ? Acceptance(call > 1) : Pass;
        var run = await h.BeginAsync();
        try
        {
            if (automatic)
                await h.Boundary!.Committed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            else
            {
                await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
                await h.StopLoopAsync();
                var acceptance = Assert.Single(await h.Store.ListReviewsAsync(run.Id),
                    r => r.Round == 1 && r.Reviewer == "acceptance");
                Assert.Equal(RunState.Queued, (await h.Scheduler.FixAsync(run.Id,
                    [$"{acceptance.Id}:criterion:AC2"], false, "Repair the selected criterion"))!.State);
            }

            var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound == 1);
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Task == repair.Number && e.Stage == "implement");
            var callsBefore = h.Runner.Calls.Count(c => c.Request.Role == "implement");
            Assert.Equal(1, callsBefore);
            if (automatic) await h.ReopenAtAllocationAsync();
            else await h.ReopenAsync();

            var source = Assert.Single(await h.Store.ListReviewsAsync(run.Id),
                r => r.Round == 1 && r.Reviewer == "acceptance");
            Assert.False(Assert.Single(source.Criteria).Met);
            var assignment = Assert.IsType<PanelRepairAssignment>(await h.Store.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
            Assert.Empty(assignment.Findings);
            Assert.Equal(new[] { $"{source.Id}:criterion:AC2" }, assignment.CriterionContext);

            const string claim = """{"dispositions":[]}""";
            var answer = h.Runner.Handler!;
            h.Runner.Handler = async (call, index, ct) =>
            {
                var result = await answer(call, index, ct);
                return call.Request.Role == "implement" ? result with { FinalText = claim } : result;
            };
            if (automatic) h.Boundary!.Release.TrySetResult();
            else await h.StartLoopAsync();

            var expected = outcome == "accepted" ? RunState.Succeeded : RunState.Failed;
            await h.Notifier.WaitForRunStateAsync(run.Id, expected);
            var calls = h.Runner.Calls.Where(c => c.Request.Role == "implement").ToArray();
            Assert.True(calls.Length > callsBefore);
            Assert.Equal(repair.Description, ImplementTaskDescription(calls[callsBefore].Request.Prompt));
            var executions = await h.Store.ListExecutionsAsync(run.Id);
            var implementation = Assert.Single(executions, e => e.Task == repair.Number && e.Stage == "implement");
            var output = await h.Store.ListOutputAsync(implementation.Id);
            Assert.Contains(output, o => o.Text.Contains("verify verify: check", StringComparison.Ordinal));
            Assert.Contains(output, o => o.Text.Contains(outcome == "verify" ? "verify verify: failed with exit code 1" : "verify verify: passed", StringComparison.Ordinal));
            Assert.All(h.Commands.CommandLines, line => Assert.Equal("check", line));
            Assert.True(h.Commands.Requests.Count >= 2);

            var reviews = await h.Store.ListReviewsAsync(run.Id);
            var taskReviews = reviews.Where(r => r.Task == repair.Number).ToArray();
            if (outcome == "verify") Assert.Empty(taskReviews);
            else
            {
                var verdict = Assert.Single(taskReviews);
                Assert.Equal(outcome == "accepted", verdict.Approved);
                Assert.Null(verdict.Reviewer);
                if (outcome == "accepted")
                {
                    var panel = Assert.Single(reviews, r => r.Round == 2 && r.Reviewer == "acceptance");
                    Assert.True(panel.Approved);
                    Assert.True(panel.Id > verdict.Id);
                    Assert.Equal(TaskState.Done, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Number == repair.Number).State);
                }
            }
            if (outcome != "accepted")
            {
                Assert.DoesNotContain(executions, e => e.Stage.StartsWith("review:", StringComparison.Ordinal) && e.Stage.EndsWith("#2", StringComparison.Ordinal));
                Assert.DoesNotContain(reviews, r => r.Task == null && r.Round > 1);
                Assert.Equal(TaskState.Failed, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Number == repair.Number).State);
                Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
            }
        }
        finally { h.Boundary?.Release.TrySetResult(); }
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

        var history = await SnapshotHumanHistoryAsync(h, run.Id,
            [$"{quality.Id}:0", $"{acceptance.Id}:error"], "Fix selected only");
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
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        await AssertHumanHistoryUnchangedAsync(reopened, run.Id, history);
        var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.Equal(new[] { $"{newQuality.Id}:0" }, assignment.Findings);
        Assert.Empty(assignment.CriterionContext);
        Assert.Contains("New blocker", repair.Description);
        Assert.DoesNotContain("Dismissed UI problem", repair.Description);
        Assert.DoesNotContain("Second problem", repair.Description);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage is "review:ui#2" or "review:ui#3");
        var retainedUi = Assert.Single(await h.Store.ListReviewsAsync(run.Id), r => r.Id == ui.Id);
        Assert.Equal(ui.Summary, retainedUi.Summary);
        Assert.Equal(ui.Findings, retainedUi.Findings);
        var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
        Assert.Equal("passed-by-decision", Assert.Single(detail.Evidence!.Reviewers, r => r.Name == "ui" && r.Round == 2).Status);
        await AssertNoRoutingAsync(h, run.Id);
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

        var history = await SnapshotHumanHistoryAsync(h, run.Id,
            [$"{quality.Id}:0", $"{error.Id}:error"], "Dismiss criterion, fix code");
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
        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        var repair = Assert.Single(await reopened.ListTasksAsync(run.Id), t => t.FixRound == 2);
        await AssertHumanHistoryUnchangedAsync(reopened, run.Id, history);
        var assignment = Assert.IsType<PanelRepairAssignment>(await reopened.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.Equal(automatic.Selected, assignment.Findings);
        Assert.Empty(assignment.CriterionContext);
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
        await AssertNoRoutingAsync(h, run.Id);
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

        await using var reopened = new SqliteRunStore(h.DatabasePath, TimeProvider.System);
        await reopened.InitializeAsync();
        Assert.Equal(RunState.ReviewFailed, (await reopened.GetRunAsync(run.Id))!.State);
        Assert.Null(await reopened.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await reopened.ListTasksAsync(run.Id));
        var decision = Assert.Single(await reopened.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Equal(1, decision.Round);
        Assert.Equal([$"{error.Id}:error"], decision.Selected);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = h.DatabasePath }.ToString());
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM panel_repair_assignments WHERE run_id = $run";
        command.Parameters.AddWithValue("$run", run.Id);
        Assert.Equal(0L, (long)(await command.ExecuteScalarAsync())!);
        var reviews = await reopened.ListReviewsAsync(run.Id);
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SQLite_resume_or_restart_keeps_one_repair_and_does_not_repeat_completed_reviewers(bool pauseInPanel, bool restart)
    {
        await using var h = new Harness(persistent: true);
        var answer = h.Runner.Handler!;
        var implementations = 0;
        var qualityPanels = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (!pauseInPanel && request.Role == "implement" && Interlocked.Increment(ref implementations) == 2)
                return Limited;
            if (pauseInPanel && IsPanel(request)
                && request.Prompt.Contains("You are the code-quality reviewer", StringComparison.Ordinal)
                && Interlocked.Increment(ref qualityPanels) == 2)
            {
                // Ensure a sibling verdict is durable before this reviewer pauses the panel.
                var runId = Assert.Single(await h.Store.ListRunsAsync()).Id;
                await EventuallyAsync(async () => (await h.Store.ListReviewsAsync(runId))
                    .Any(r => r.Round == 2 && r.Reviewer == "acceptance"));
                return Limited;
            }
            return await answer(call, index, ct);
        };
        var run = await h.ExecuteAsync(RunState.Paused);
        var allocation = await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id);
        Assert.NotNull(allocation);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var savedAssignment = Assert.IsType<PanelRepairAssignment>(await h.Store.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.NotEmpty(savedAssignment.Findings);
        Assert.NotEmpty(savedAssignment.CriterionContext);
        Assert.Equal(pauseInPanel ? TaskState.Done : TaskState.Running, repair.State);
        var savedReviews = (await h.Store.ListReviewsAsync(run.Id)).ToList();
        var savedCommit = run.CommitSha;
        var savedWorkspace = run.WorktreePath;

        var queued = await h.Scheduler.SubmitAsync("text", "Wait for account limit", "summary only");
        if (restart)
        {
            await h.ReopenAsync();
            await h.StartLoopAsync();
        }
        Assert.Equal(RunState.Paused, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(queued.Id))!.State);
        Assert.Empty(await h.Store.ListExecutionsAsync(queued.Id));
        Assert.Equal(allocation, await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        await h.Scheduler.ResumeAsync(run.Id);
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);

        var final = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(allocation, await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Equal(2, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(repair.Number, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null).Number);
        var resumedAssignment = Assert.IsType<PanelRepairAssignment>(await h.Store.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.Equal(savedAssignment.Findings, resumedAssignment.Findings);
        Assert.Equal(savedAssignment.CriterionContext, resumedAssignment.CriterionContext);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        foreach (var saved in savedReviews)
            Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(Assert.Single(reviews, r => r.Id == saved.Id)));
        Assert.Equal(3, reviews.Count(r => r.Round == 1));
        Assert.Single(reviews, r => r.Round == 2 && r.Reviewer == "acceptance");
        Assert.Single(reviews, r => r.Round == 2 && r.Reviewer == "code-quality");
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "review:acceptance#2");
        Assert.Equal(pauseInPanel ? 2 : 1, executions.Count(e => e.Stage == "review:code-quality#2"));
        Assert.Equal(pauseInPanel ? 2 : 3, executions.Count(e => e.Stage == "implement"));
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Single(h.Workspaces.Calls, c => c == "create");
        Assert.Equal(restart ? 1 : 0, h.Workspaces.Calls.Count(c => c == "open"));
        Assert.Equal(savedWorkspace, final.WorktreePath);
        Assert.Equal(savedCommit, final.CommitSha);
        Assert.Single(await h.Store.ListPausesAsync(run.Id));
        Assert.Empty(await h.Store.ListInterventionsAsync(run.Id));
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
        AssertNoHosting(h, final);
        await AssertNoRoutingAsync(h, run.Id);
    }

    [Fact]
    public async Task Interrupted_running_repair_is_failed_on_startup_and_explicit_retry_does_not_refund_allocation()
    {
        await using var h = new Harness(persistent: true);
        var answer = h.Runner.Handler!;
        var implementations = 0;
        h.Runner.Handler = (call, index, ct) => call.Request.Role == "implement"
            && Interlocked.Increment(ref implementations) == 2 ? Task.FromResult(Limited) : answer(call, index, ct);
        var run = await h.ExecuteAsync(RunState.Paused);
        await h.StopLoopAsync();
        var allocation = await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        var savedAssignment = Assert.IsType<PanelRepairAssignment>(await h.Store.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.NotEmpty(savedAssignment.Findings);
        // A crash image, not graceful shutdown: implementation and run were still Running.
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        var interrupted = await h.Store.AddExecutionAsync(run.Id, "implement", "implement", "sonnet", task: repair.Number);
        Directory.CreateDirectory(run.WorktreePath!); // Explicit retry checks that the retained worktree exists.
        await h.ReopenAsync();
        await h.StartLoopAsync();
        var failed = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Failed, failed.State);
        Assert.Equal("factory restarted", failed.FailureReason);
        Assert.Equal(TaskState.Stopped, Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.Number == repair.Number).State);
        Assert.Equal(ExecutionState.Failed, Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Id == interrupted.Id).State);
        Assert.Equal(run.WorktreePath, failed.WorktreePath);
        Assert.Equal(run.CommitSha, failed.CommitSha);
        Assert.Equal(allocation, await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));

        await h.Scheduler.RetryAsync(run.Id, "Retry interrupted repair");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.ReviewFailed);
        Assert.Equal(allocation, await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Replaced, Assert.Single(tasks, t => t.Number == repair.Number).State);
        var retainedAssignment = Assert.IsType<PanelRepairAssignment>(await h.Store.GetPanelRepairAssignmentAsync(run.Id, repair.Number));
        Assert.Equal(savedAssignment.Findings, retainedAssignment.Findings);
        Assert.Equal(savedAssignment.CriterionContext, retainedAssignment.CriterionContext);
        Assert.Single(tasks, t => t.FixRound != null && t.State == TaskState.Done);
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Max(r => r.Round));
        Assert.DoesNotContain(await h.Store.ListReviewDecisionsAsync(run.Id), d => d.Action == ReviewAction.Accept);
        AssertNoHosting(h, (await h.Store.GetRunAsync(run.Id))!);
    }

    [Fact]
    public async Task Parallel_read_only_panel_finishes_before_allocation_and_repair_keeps_the_run_slot()
    {
        await using var h = new Harness(maxActiveRuns: 1);
        var answer = h.Runner.Handler!;
        var allReviewers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePanel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var repairEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRepair = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var implementations = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (IsPanel(call.Request) && Interlocked.Increment(ref entered) <= 3)
            {
                Assert.Equal(ToolProfile.WorktreeRead, call.Request.Tools);
                if (Volatile.Read(ref entered) == 3) allReviewers.TrySetResult();
                await releasePanel.Task.WaitAsync(ct);
            }
            if (call.Request.Role == "implement" && Interlocked.Increment(ref implementations) == 2)
            {
                repairEntered.TrySetResult();
                await releaseRepair.Task.WaitAsync(ct);
            }
            return await answer(call, index, ct);
        };
        var run = await h.BeginAsync();
        await allReviewers.Task.WaitAsync(TimeSpan.FromSeconds(10)); // A serial panel cannot reach this barrier.
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        var queued = await h.Scheduler.SubmitAsync("text", "Other run", "summary only");
        releasePanel.TrySetResult();
        await repairEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Equal(3, (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Round == 1));
        Assert.Equal(RunState.Running, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(RunState.Queued, (await h.Store.GetRunAsync(queued.Id))!.State);
        Assert.Empty(await h.Store.ListExecutionsAsync(queued.Id));
        releaseRepair.TrySetResult();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        await h.Notifier.WaitForRunStateAsync(queued.Id, RunState.Succeeded);
        var history = h.Notifier.Runs.ToList();
        Assert.True(history.FindIndex(r => r.Id == run.Id && r.State == RunState.Succeeded)
            < history.FindIndex(r => r.Id == queued.Id && r.State == RunState.Running),
            "The queued run must not acquire the slot before repair and final re-review finish.");
        Assert.All(h.Runner.Requests.Where(IsPanel), request => Assert.Equal(ToolProfile.WorktreeRead, request.Tools));
        AssertNoHosting(h, (await h.Store.GetRunAsync(run.Id))!);
    }

    [Fact]
    public async Task Stop_wins_when_the_last_panel_response_is_returning()
    {
        await using var h = new Harness();
        var answer = h.Runner.Handler!;
        var lastReviewer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Runner.Handler = async (call, index, ct) =>
        {
            var result = await answer(call, index, ct);
            if (IsPanel(call.Request) && call.Request.Prompt.Contains("You are the ui reviewer", StringComparison.Ordinal))
            {
                lastReviewer.TrySetResult();
                // Deliberately return a verdict despite cancellation, as an agent finishing concurrently can do.
                await release.Task;
            }
            return result;
        };
        var run = await h.BeginAsync();
        await lastReviewer.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var stopping = h.Scheduler.StopAsync(run.Id);
        try
        {
            await EventuallyAsync(() => Task.FromResult(h.Runner.Calls.Any(c => c.Request.Role == "review")
                && stopping.IsCompleted));
        }
        finally { release.TrySetResult(); }
        Assert.True(await stopping);
        await h.StopLoopAsync();
        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Opt_in_does_not_add_review_or_repair_to_summary_only_or_review_disabled_runs(bool summaryOnly)
    {
        await using var h = new Harness(review: false);
        var run = await h.BeginAsync(summaryOnly ? null : "r");
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        if (summaryOnly)
        {
            Assert.Equal("summarise", Assert.Single(executions).Stage);
            Assert.Empty(await h.Store.ListTasksAsync(run.Id));
            Assert.Empty(h.Workspaces.Calls);
        }
        else
        {
            Assert.Single(await h.Store.ListTasksAsync(run.Id));
            Assert.Single(executions, e => e.Stage == "implement");
            Assert.Single(h.Commands.Requests);
            Assert.Single(h.Workspaces.CommitMessages);
        }
        AssertNoHosting(h, (await h.Store.GetRunAsync(run.Id))!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Task_rejection_preserves_feedback_and_attempt_budget_without_panel_repair(bool retryPasses)
    {
        await using var h = new Harness(maxAttempts: 2, maxReplans: 0);
        var answer = h.Runner.Handler!;
        var taskReviews = 0;
        h.PanelResponse = (owner, _) => owner == "acceptance" ? Acceptance(true) : Pass;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (call.Request.Role == "review" && !IsPanel(call.Request))
                return new AgentResult(true, null, 1, 1,
                    Interlocked.Increment(ref taskReviews) == 1 || !retryPasses
                         ? """
                           {"summary":"Task feedback","findings":[
                           {"severity":"must","criterion":"AC2","problem":"First problem","fix":"Exercise the repaired path for an empty order","criterionEvidence":{"kind":"defect","trigger":"Repair an empty order","failure":"The repaired path fails for an empty order"}},
                           {"severity":"must","criterion":"AC2","problem":"Second problem","fix":"Exercise the repaired path for a populated order","criterionEvidence":{"kind":"defect","trigger":"Repair a populated order","failure":"The repaired path fails for a populated order"}}]}
                           """
                         : Pass);
            var result = await answer(call, index, ct);
            if (call.Request.Role == "implement" && call.Request.Prompt.Contains("<task_review_checklist>"))
            {
                using var checklist = JsonDocument.Parse(call.Request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
                result = result with { FinalText = JsonSerializer.Serialize(new { dispositions = checklist.RootElement.EnumerateArray().Select(e => new
                { id = e.GetProperty("id").GetString(), status = "addressed", change = "Synthetic repair", reference = "TaskTest asserts repair" }).ToArray() }) };
            }
            return result;
        };
        var run = await h.ExecuteAsync(retryPasses ? RunState.Succeeded : RunState.Failed);
        Assert.Null(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Empty(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(retryPasses ? 1 : 0, h.Workspaces.CommitMessages.Count);
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "investigate");
        Assert.Equal(new[] { 1, 2 }, executions.Where(e => e.Stage == "implement").Select(e => e.Attempt));
        Assert.DoesNotContain(executions, ReviewerRoutingRound.IsRoutingExecution);
        string[] expectedPanel = retryPasses ? ["review:acceptance#1", "review:code-quality#1", "review:ui#1"] : [];
        Assert.Equal(expectedPanel, executions.Where(e => e.Stage.StartsWith("review:")).Select(e => e.Stage).Order());
        Assert.Equal(2, taskReviews);
        var implementations = h.Runner.Requests.Where(r => r.Role == "implement").ToList();
        Assert.Contains("First problem", implementations[1].Prompt);
        if (!retryPasses) Assert.DoesNotContain(h.Runner.Requests, IsPanel);
        Assert.DoesNotContain(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        Assert.Empty(await h.Store.ListReplansAsync(run.Id));
        var rejection = (await h.Store.ListStoredFeedbackAsync(run.Id)).First();
        Assert.Equal("review-rejected", rejection.Feedback.Reason);
        Assert.Contains(executions, e => e.Id == rejection.Feedback.ReviewExecutionId && e.Stage == "review" && e.Attempt == 1);
        AssertNoHosting(h, run);
    }

    [Fact]
    public async Task Unresolved_benchmark_panel_after_one_repair_still_stops_and_grades_failed_without_cleaning_work()
    {
        await using var h = new Harness(persistent: true);
        await h.Store.InitializeAsync();
        var repoPath = h.Config.Repos["r"].Path;
        var stateDirectory = Path.GetDirectoryName(repoPath)!;
        var bench = await h.Store.CreateBenchAsync("automatic repair regression", 1,
            BenchConfigSnapshot.Capture(h.Config, stateDirectory).ToJson(),
            [new BenchRunSpec("alpha", 1, "Benchmark", PbiSnapshot.Create("PBI"), "r", repoPath, "abc1234")]);
        var run = Assert.Single(await h.Store.ListRunsAsync());
        h.Observer.OnGrade = async (current, ct) =>
        {
            Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(current.Id))!.State);
            await new BenchGrader(h.Store, h.Store, h.Commands, h.Workspaces, h.Config, stateDirectory).GradeAsync(current, ct);
        };
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Stopped);
        await h.Observer.Graded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var item = Assert.Single(await h.Store.ListBenchItemsAsync(bench.Id));
        Assert.Equal(BenchResults.Failed, item.Result);
        Assert.Null(item.GradeJson);
        Assert.Equal(new[] { RunState.ReviewFailed, RunState.Stopped }, h.Notifier.StatesOf(run.Id).TakeLast(2));
        Assert.NotNull(await h.Store.GetAutomaticFinalReviewRepairAsync(run.Id));
        Assert.Equal(2, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Max(r => r.Round));
        var decision = Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        Assert.Equal(ReviewAction.SendBack, decision.Action);
        Assert.Empty(decision.Dismissed);
        var retained = (await h.Store.GetRunAsync(run.Id))!;
        Assert.NotNull(retained.CommitSha);
        Assert.NotNull(retained.WorktreePath);
        Assert.Empty(await h.Store.ListInterventionsAsync(run.Id));
        Assert.DoesNotContain(RunState.Succeeded, h.Notifier.StatesOf(run.Id));
        AssertNoHosting(h, retained);
    }

    [Fact]
    public async Task No_change_repair_keeps_explanation_and_commit_but_still_requires_panel_judgment()
    {
        await using var h = new Harness(persistent: true);
        var answer = h.Runner.Handler!;
        var implementations = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (call.Request.Role == "implement" && Interlocked.Increment(ref implementations) == 2)
            {
                h.Workspaces.ChangedFiles = [[]];
                await call.OnOutput(new AgentOutput("text", "The finding is incorrect; no change needed."));
            }
            return await answer(call, index, ct);
        };
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        var repair = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.FixRound != null);
        Assert.Equal(TaskState.Done, repair.State);
        Assert.Contains("The finding is incorrect", repair.Explanation);
        Assert.Empty(repair.ChangedFiles!);
        Assert.Equal(run.CommitSha, repair.CommitSha);
        Assert.Single(h.Workspaces.CommitMessages);
        Assert.Equal(2, h.Commands.Requests.Count);
        Assert.Equal(2, (await h.Store.ListReviewsAsync(run.Id)).Count(r => r.Task != null));
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Round == 2 && r.Status == ReviewStatus.Fail);
        Assert.Equal(ReviewAction.SendBack, Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id)).Action);
        Assert.Empty(await h.Store.ListInterventionsAsync(run.Id));
        AssertNoHosting(h, run);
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
