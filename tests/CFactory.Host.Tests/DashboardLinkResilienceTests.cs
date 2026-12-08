using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Host;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

public class DashboardLinkResilienceTests
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Generous = TimeSpan.FromSeconds(15);

    private static async Task WaitForAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Generous;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    private static async Task<DashboardLink> StartAsync(Uri url, IRunStore store, ILogger<DashboardLink>? log = null,
        int queueCapacity = 1000, TimeSpan? warnAfter = null)
    {
        var link = new DashboardLink(url, store, FastRetry, log, queueCapacity, warnAfter);
        await link.StartAsync(CancellationToken.None);
        return link;
    }

    [Fact]
    public async Task Detail_request_returns_null_when_factory_stops_while_it_is_pending()
    {
        var runs = new GatedRunStore(new InMemoryRunStore());
        var run = runs.Inner.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartAsync(hub.Url, runs);
        await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

        var gate = runs.Block();
        var pending = hub.Store.GetRunDetailAsync(run.Id);
        await gate.Entered.WaitAsync(Generous);
        await link.StopAsync(CancellationToken.None);

        Assert.Null(await pending.WaitAsync(Generous));
        gate.Release();
    }

    [Fact]
    public async Task Detail_request_returns_null_for_a_stale_connection_id()
    {
        await using var hub = await HubHost.StartAsync();
        hub.Store.SetConnected("no-such-connection", new FactoryStateDto("BOX", []));

        Assert.Null(await hub.Store.GetRunDetailAsync(1));
    }

    [Fact]
    public async Task Failed_state_send_is_logged_and_retried_while_connected()
    {
        var inner = new InMemoryRunStore();
        inner.SeedRun("only", "text", RunState.Queued);
        var flaky = new FlakyRunStore(inner);
        flaky.FailListRunsTimes(1);
        var log = new ListLogger();
        await using var hub = await HubHost.StartAsync();
        var link = await StartAsync(hub.Url, flaky, log);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected after a failed state send");

            Assert.Equal(["only"], hub.Store.Queue.Select(r => r.Title));
            Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("database is busy"));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Connect_failures_are_silent_at_first_then_warned_once_without_stack_and_recovery_logged_once()
    {
        var log = new ListLogger();
        var port = TestPorts.Free();
        var link = await StartAsync(new Uri($"http://127.0.0.1:{port}"), new InMemoryRunStore(), log,
            warnAfter: TimeSpan.FromSeconds(1));
        HubHost? hub = null;
        try
        {
            await Task.Delay(400);
            Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);

            await WaitForAsync(() => log.Entries.Any(e => e.Level == LogLevel.Warning), "failure warned");
            await Task.Delay(600);
            var warning = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
            Assert.False(warning.HasException);

            hub = await HubHost.StartAsync(port);
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
            Assert.Single(log.Entries, e => e.Level == LogLevel.Information);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
            if (hub is not null) await hub.DisposeAsync();
        }
    }

    [Fact]
    public async Task Connecting_after_a_short_failing_spell_logs_nothing()
    {
        var log = new ListLogger();
        var port = TestPorts.Free();
        var link = await StartAsync(new Uri($"http://127.0.0.1:{port}"), new InMemoryRunStore(), log,
            warnAfter: TimeSpan.FromSeconds(30));
        HubHost? hub = null;
        try
        {
            await Task.Delay(400);
            hub = await HubHost.StartAsync(port);
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Warning);
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("connected to"));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
            if (hub is not null) await hub.DisposeAsync();
        }
    }

    [Fact]
    public async Task Queue_overflow_while_connected_is_repaired_with_fresh_state()
    {
        var inner = new InMemoryRunStore();
        var run = inner.SeedRun("r", "text", RunState.Running);
        var runs = new GatedRunStore(inner);
        await using var hub = await HubHost.StartAsync();
        var link = await StartAsync(hub.Url, runs, queueCapacity: 2);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var gate = runs.Block();
            await link.RunChangedAsync(run);
            await gate.Entered.WaitAsync(Generous);
            // The sender is stuck on the first item: two more fill the queue, the terminal change is dropped.
            await link.RunChangedAsync(run);
            await link.RunChangedAsync(run);
            var finished = await inner.SetRunStateAsync(run.Id, RunState.Succeeded);
            await link.RunChangedAsync(finished);
            gate.Release();

            await WaitForAsync(() => hub.Store.Finished.Any(r => r.Id == run.Id), "terminal state shown");
            Assert.Empty(hub.Store.Active);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }
}

/// <summary>Delegating store whose GetRun and ListExecutions calls can be held until the test releases them.</summary>
public sealed class GatedRunStore(InMemoryRunStore inner) : IRunStore
{
    private volatile Gate? _gate;

    public InMemoryRunStore Inner => inner;

    public Gate Block() => _gate = new Gate();

    private async Task PassGateAsync()
    {
        var gate = _gate;
        if (gate is null) return;
        gate.EnteredSignal.TrySetResult();
        await gate.Released.Task;
    }

    public sealed class Gate
    {
        public TaskCompletionSource EnteredSignal { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => EnteredSignal.Task;
        public void Release() => Released.TrySetResult();
    }

    public Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null, long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode, string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null) => inner.AddRunAsync(source, title, snapshot, repo, repoPath, proceedsFrom, agentBackend, hostingProvider, githubRepository);

    public async Task<Run?> GetRunAsync(long id)
    {
        await PassGateAsync();
        return await inner.GetRunAsync(id);
    }

    public Task<IReadOnlyList<Run>> ListRunsAsync() => inner.ListRunsAsync();
    public Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null) => inner.SetRunStateAsync(id, state, failureReason);
    public Task<Run?> SetRunHeldAsync(long id, bool isHeld) => inner.SetRunHeldAsync(id, isHeld);
    public Task<Run> PauseRunAsync(long id, DateTimeOffset resumeAt) => inner.PauseRunAsync(id, resumeAt);
    public Task<IReadOnlyList<RunPause>> ListPausesAsync(long runId) => inner.ListPausesAsync(runId);
    public Task AddInterventionAsync(long runId, string kind, string? note = null) => inner.AddInterventionAsync(runId, kind, note);
    public Task<IReadOnlyList<Intervention>> ListInterventionsAsync(long runId) => inner.ListInterventionsAsync(runId);
    public Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1, int? task = null) => inner.AddExecutionAsync(runId, stage, role, model, attempt, task);
    public Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error, ExecutionUsage? usage = null) => inner.FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error, usage);
    public Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text) => inner.AppendOutputAsync(executionId, kind, text);

    public async Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId)
    {
        await PassGateAsync();
        return await inner.ListExecutionsAsync(runId);
    }

    public Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId) => inner.ListOutputAsync(executionId);
    public Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath, string? baseCommit = null) =>
        inner.SetRunWorkspaceAsync(id, branch, worktreePath, baseCommit);
    public Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles) => inner.SetRunCommitAsync(id, commitSha, changedFiles);
    public Task<Run> ClearRunWorktreeAsync(long id) => inner.ClearRunWorktreeAsync(id);
    public Task<Run> SetRunPullRequestAsync(long id, long pullRequestId, string pullRequestUrl) => inner.SetRunPullRequestAsync(id, pullRequestId, pullRequestUrl);
    public Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null) => inner.AddFeedbackAsync(runId, step, feedback, task);
    public Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null, int? task = null) => inner.ListFeedbackAsync(runId, step, task);
    public Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId) => inner.ListStoredFeedbackAsync(runId);
    public Task<long> AddReviewAsync(long runId, Review review) => inner.AddReviewAsync(runId, review);
    public Task AddReviewDecisionAsync(long runId, ReviewDecision decision) => inner.AddReviewDecisionAsync(runId, decision);
    public Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId) => inner.ListReviewDecisionsAsync(runId);
    public Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation) => inner.SetTaskExplanationAsync(runId, number, explanation);
    public Task RecordEmptyLegacyReviewRoundAsync(long runId, int round) => inner.RecordEmptyLegacyReviewRoundAsync(runId, round);
    public Task<IReadOnlyList<LegacyReviewRoundEvidence>> ListLegacyReviewRoundEvidenceAsync(long runId) => inner.ListLegacyReviewRoundEvidenceAsync(runId);

    public Func<Task>? BeforeListReviews { get; set; }

    public async Task<IReadOnlyList<Review>> ListReviewsAsync(long runId)
    {
        if (BeforeListReviews is { } before) await before();
        return await inner.ListReviewsAsync(runId);
    }
    public Task ReplaceVerifyResultsAsync(long runId, IReadOnlyList<VerifyResult> results) => inner.ReplaceVerifyResultsAsync(runId, results);
    public Task<IReadOnlyList<VerifyResult>> ListVerifyResultsAsync(long runId) => inner.ListVerifyResultsAsync(runId);
    public Task AddSpecificationAsync(long runId, Specification specification) => inner.AddSpecificationAsync(runId, specification);
    public Task<Specification?> GetSpecificationAsync(long runId) => inner.GetSpecificationAsync(runId);
    public Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) => inner.AddTasksAsync(runId, plan, drafts);
    public Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) => inner.ReplacePendingTasksAsync(runId, plan, drafts);
    public Task<IReadOnlyList<PlanTask>> ReplaceTasksAsync(long runId, int plan, IReadOnlyList<int> replaceNumbers, IReadOnlyList<TaskDraft> drafts) => inner.ReplaceTasksAsync(runId, plan, replaceNumbers, drafts);
    public Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId) => inner.ListTasksAsync(runId);
    public Task<Run> UnblockTasksAsync(long runId, string? note) => inner.UnblockTasksAsync(runId, note);
    public Task<IReadOnlyList<RunUnblock>> ListUnblocksAsync(long runId) => inner.ListUnblocksAsync(runId);
    public Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state) => inner.SetTaskStateAsync(runId, number, state);
    public Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles, int? linesAdded = null, int? linesRemoved = null) => inner.SetTaskDoneAsync(runId, number, commitSha, changedFiles, linesAdded, linesRemoved);
    public Task AddReplanAsync(long runId, Replan replan) => inner.AddReplanAsync(runId, replan);
    public Task<IReadOnlyList<Replan>> ListReplansAsync(long runId) => inner.ListReplansAsync(runId);
    public Task<int> FailInterruptedRunsAsync(string reason) => inner.FailInterruptedRunsAsync(reason);
    public Task<PrOutcome?> GetPrOutcomeAsync(long runId) => inner.GetPrOutcomeAsync(runId);
    public Task UpsertPrOutcomeAsync(PrOutcome outcome) => inner.UpsertPrOutcomeAsync(outcome);
    public Task<IReadOnlyList<PrOutcome>> ListPrOutcomesAsync() => inner.ListPrOutcomesAsync();
}

public sealed class ListLogger : ILogger<DashboardLink>
{
    private readonly object _lock = new();
    private readonly List<(LogLevel Level, string Message, bool HasException)> _entries = [];

    public IReadOnlyList<(LogLevel Level, string Message, bool HasException)> Entries
    {
        get { lock (_lock) return [.. _entries]; }
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var text = formatter(state, exception) + (exception is null ? "" : " " + exception.Message);
        lock (_lock) _entries.Add((logLevel, text, exception is not null));
    }
}
