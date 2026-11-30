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

        public Harness(bool? enabled = true, int maxRounds = 5, bool persistent = false,
            string? repairFailure = null, bool secondPanelError = false)
        {
            Directory.CreateDirectory(_root);
            Store = new SqliteRunStore(Path.Combine(_root, "runs.db"), TimeProvider.System);
            var config = new FactoryConfig
            {
                MaxAttempts = 1, MaxReplans = 0, MaxReviewRounds = maxRounds,
                Repos = new() { ["r"] = new RepoConfig { Path = Path.Combine(_root, "repo"),
                    Verify = [new VerifyCommand { Name = "verify", Command = "check" }] } },
                Reviewers = [new() { Name = "acceptance" }, new() { Name = "code-quality" }, new() { Name = "ui" }],
            };
            if (enabled is { } optIn) config = config with { AutoFinalReviewRepair = optIn };
            var pipelines = new PipelineSelector(Store, Workspaces, config, Path.Combine(_root, "trees"), Commands,
                new RulesLocation(Path.Combine(_root, "rules"), false));
            Scheduler = new RunScheduler(Store, Runner, pipelines, Workspaces, config, Notifier, _root,
                passRetryDelay: TimeSpan.Zero);
            var qualityCalls = 0;
            var acceptanceCalls = 0;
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
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(10, 1)]
    public async Task Persistent_findings_are_bounded_by_one_allocation_and_maximum_rounds(int maxRounds, int repairs)
    {
        await using var h = new Harness(maxRounds: maxRounds, persistent: true);
        var run = await h.ExecuteAsync(RunState.ReviewFailed);
        Assert.Equal(1 + repairs, (await h.Store.ListTasksAsync(run.Id)).Count);
        Assert.Equal(repairs, (await h.Store.ListReviewDecisionsAsync(run.Id)).Count);
        Assert.Equal(1 + repairs, (await h.Store.ListReviewsAsync(run.Id)).Max(r => r.Round));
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
