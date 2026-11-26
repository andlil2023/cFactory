using System.Threading.Channels;

namespace CFactory.Core;

/// <summary>A proceed that cannot be done; the message says why.</summary>
public sealed class ProceedRefusedException(string message) : Exception(message);

public sealed class RunScheduler(IRunStore store, IAgentRunner runner, IPipelineSelector pipelines,
    IWorkspaceProvider workspaces, FactoryConfig config, IRunNotifier notifier, string workRoot,
    Action<string, Exception>? onError = null, TimeSpan? passRetryDelay = null, TimeProvider? timeProvider = null,
    Action<string>? log = null)
{
    /// <summary>A paused run resumes this long after the limit's reset time.</summary>
    private static readonly TimeSpan ResetMargin = TimeSpan.FromMinutes(1);
    /// <summary>The longest single wait; a longer pause waits in several rounds.</summary>
    private static readonly TimeSpan MaxWait = TimeSpan.FromDays(20);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly Dictionary<long, CancellationTokenSource> _waits = [];
    private readonly List<Task> _waitTasks = [];
    private readonly Dictionary<long, RunContext> _paused = [];
    private readonly Dictionary<long, RunContext> _contexts = [];
    private readonly TimeSpan _passRetryDelay = passRetryDelay ?? TimeSpan.FromSeconds(2);

    /// <summary>The local time as the "usage limit: paused until" line shows it.</summary>
    public static string FormatLocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<long, CancellationTokenSource> _running = [];
    private readonly Dictionary<long, Task> _tasks = [];

    public async Task<Run> SubmitAsync(string source, string title, string snapshotText,
        string? repo = null, string? repoPath = null)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title is required.", nameof(title));
        if (string.IsNullOrWhiteSpace(snapshotText)) throw new ArgumentException("Snapshot text is required.", nameof(snapshotText));

        var run = await store.AddRunAsync(source, title, PbiSnapshot.Create(snapshotText), repo, repoPath);
        await NotifyAsync(n => n.RunChangedAsync(run));
        _wake.Writer.TryWrite(true);
        return run;
    }

    /// <summary>Null when the run does not exist. Throws ProceedRefusedException when it cannot be proceeded.</summary>
    public async Task<Run?> ProceedAsync(long runId)
    {
        Run proceeded;
        await _gate.WaitAsync();
        try
        {
            var original = await store.GetRunAsync(runId);
            if (original is null) return null;
            if (original.State != RunState.NeedsClarification)
                throw new ProceedRefusedException($"Run #{runId} is {original.State}. Only a run that needs clarification can be proceeded.");
            if (original.Repo is null || !config.TryGetRepo(original.Repo, out _, out var repo))
                throw new ProceedRefusedException($"Repository '{original.Repo}' is no longer configured.");
            var specification = await store.GetSpecificationAsync(runId)
                ?? throw new ProceedRefusedException($"Run #{runId} has no specification.");

            proceeded = await store.AddRunAsync(original.Source, original.Title, original.Snapshot, original.Repo, repo.Path, runId);
            try
            {
                await store.AddSpecificationAsync(proceeded.Id, specification with
                {
                    Outcome = SpecificationOutcome.Proceeded,
                    Gaps = [.. specification.Gaps.Select(g => g with { Accepted = g.Severity == GapSeverity.Blocking })],
                });
                // The original's tasks become the new run's plan 1. An original without tasks gives none: the task loop
                // then makes the one task.
                var tasks = await store.ListTasksAsync(runId);
                if (tasks.Count > 0)
                    await store.AddTasksAsync(proceeded.Id, 1,
                        [.. tasks.OrderBy(t => t.Number).Select(t => new TaskDraft(t.Title, t.Description, t.Criteria, t.Areas))]);
            }
            catch (Exception)
            {
                // Leave no Queued run without its specification and its tasks. The loop waits for the gate, so it has not
                // started it.
                // If the stop fails too, the original error is the one rethrown; ExecuteStepsAsync fails such a run.
                try
                {
                    await store.SetRunStateAsync(proceeded.Id, RunState.Stopped);
                }
                catch (Exception stopError)
                {
                    Report($"could not stop run {proceeded.Id} after its specification failed to save", stopError);
                }
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }

        await NotifyAsync(n => n.RunChangedAsync(proceeded));
        _wake.Writer.TryWrite(true);
        return proceeded;
    }

    public async Task<bool> StopAsync(long runId)
    {
        await _gate.WaitAsync();
        try
        {
            var run = await store.GetRunAsync(runId);
            if (run is null) return false;

            switch (run.State)
            {
                case RunState.Queued:
                    var stopped = await store.SetRunStateAsync(runId, RunState.Stopped);
                    await NotifyAsync(n => n.RunChangedAsync(stopped));
                    return true;
                case RunState.Running:
                    CancellationTokenSource? cts;
                    lock (_sync) _running.TryGetValue(runId, out cts);
                    if (cts is null) return false;
                    cts.Cancel();
                    return true;
                case RunState.Paused:
                    CancelWait(runId);
                    lock (_sync)
                    {
                        _paused.Remove(runId);
                        _contexts.Remove(runId);
                    }
                    await TryStopRunningTasksAsync(runId);
                    var pausedStopped = await store.SetRunStateAsync(runId, RunState.Stopped);
                    await NotifyAsync(n => n.RunChangedAsync(pausedStopped));
                    return true;
                default:
                    return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Resumes a Paused run at once. Null when the run does not exist; throws ProceedRefusedException when it is not Paused.
    /// </summary>
    public async Task<Run?> ResumeAsync(long runId)
    {
        await _gate.WaitAsync();
        try
        {
            var run = await store.GetRunAsync(runId);
            if (run is null) return null;
            if (run.State != RunState.Paused)
                throw new ProceedRefusedException($"Run #{runId} is {run.State}. Only a paused run can be resumed.");
            return await ResumeLockedAsync(runId);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Paused to Running and the pipeline runs again. The gate is held.</summary>
    private async Task<Run> ResumeLockedAsync(long runId)
    {
        CancelWait(runId);
        var run = await store.SetRunStateAsync(runId, RunState.Running);
        await NotifyAsync(n => n.RunChangedAsync(run));
        StartRun(run);
        return run;
    }

    private void StartRun(Run run)
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _running[run.Id] = cts;
            _tasks[run.Id] = Task.Run(() => ExecuteRunAsync(run, cts));
        }
    }

    private void CancelWait(long runId)
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_waits.Remove(runId, out cts)) return;
        }
        cts.Cancel();
    }

    private void StartWait(long runId, DateTimeOffset resumeAt)
    {
        var cts = new CancellationTokenSource();
        lock (_sync)
        {
            _waits[runId] = cts;
            _waitTasks.Add(Task.Run(() => WaitAndResumeAsync(runId, resumeAt, cts)));
        }
    }

    private async Task WaitAndResumeAsync(long runId, DateTimeOffset resumeAt, CancellationTokenSource wait)
    {
        try
        {
            while (_time.GetUtcNow() < resumeAt)
            {
                var left = resumeAt - _time.GetUtcNow();
                await Task.Delay(left < MaxWait ? left : MaxWait, _time, wait.Token);
            }

            await _gate.WaitAsync(wait.Token);
            try
            {
                // Stopped or resumed by hand while this wait was cancelled: it is no longer the wait of the run.
                wait.Token.ThrowIfCancellationRequested();
                var run = await store.GetRunAsync(runId);
                if (run is { State: RunState.Paused }) await ResumeLockedAsync(runId);
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped, resumed by hand, or factory shutdown.
        }
        catch (Exception ex)
        {
            Report($"could not resume run {runId}", ex);
        }
    }

    /// <summary>
    /// The run was stopped by a usage limit: it becomes Paused with its resume time (the reset time plus a minute, or now
    /// plus usageLimitWaitMinutes), and its wait starts. Queued runs do not start while it is Paused.
    /// </summary>
    private async Task PauseAsync(Run run, RunContext context, UsageLimitException limit)
    {
        DateTimeOffset resumeAt;
        Run paused;
        await _gate.WaitAsync();
        try
        {
            resumeAt = limit.ResetsAt is { } reset
                ? reset + ResetMargin
                : _time.GetUtcNow().AddMinutes(config.EffectiveUsageLimitWaitMinutes);
            paused = await store.PauseRunAsync(run.Id, resumeAt);
            lock (_sync) _paused[run.Id] = context;
            StartWait(run.Id, resumeAt);
        }
        finally
        {
            _gate.Release();
        }

        var line = $"usage limit: paused until {FormatLocalTime(resumeAt)}";
        try
        {
            log?.Invoke($"run {run.Id} {line}");
        }
        catch (Exception)
        {
            // The log sink must never affect the scheduler.
        }
        try
        {
            var output = await store.AppendOutputAsync(limit.ExecutionId, "system", line);
            await NotifyAsync(n => n.OutputAppendedAsync(run.Id, output));
        }
        catch (Exception ex)
        {
            Report($"could not write the pause line of run {run.Id}", ex);
        }
        await NotifyAsync(n => n.RunChangedAsync(paused));
    }

    public async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await store.FailInterruptedRunsAsync("factory restarted");
            // A run that was Paused when the factory stopped stays Paused: it resumes at its time (at once when overdue).
            var adopted = false;
            while (true)
            {
                var passFailed = false;
                try
                {
                    if (!adopted)
                    {
                        foreach (var paused in (await store.ListRunsAsync()).Where(r => r.State == RunState.Paused))
                            StartWait(paused.Id, paused.ResumeAt ?? _time.GetUtcNow());
                        adopted = true;
                    }
                    await StartQueuedRunsAsync();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing store pass must not end the loop or strand queued runs: retry after a delay.
                    Report("scheduler pass failed", ex);
                    passFailed = true;
                }
                if (passFailed) await Task.Delay(_passRetryDelay, ct);
                else await _wake.Reader.ReadAsync(ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Factory shutdown.
        }
        finally
        {
            await StopAllRunningAsync();
        }
    }

    private async Task StartQueuedRunsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            int active;
            lock (_sync) active = _running.Count;
            var free = config.MaxActiveRuns - active;
            if (free <= 0) return;

            var all = await store.ListRunsAsync();
            // The limit is per account: while a run is Paused no agent starts for any run.
            if (all.Any(r => r.State == RunState.Paused)) return;

            var queued = all
                .Where(r => r.State == RunState.Queued)
                .OrderBy(r => r.Id)
                .Take(free)
                .ToList();

            foreach (var queuedRun in queued)
            {
                var run = await store.SetRunStateAsync(queuedRun.Id, RunState.Running);
                await NotifyAsync(n => n.RunChangedAsync(run));
                StartRun(run);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopAllRunningAsync()
    {
        Task[] tasks;
        lock (_sync)
        {
            foreach (var cts in _running.Values) cts.Cancel();
            foreach (var cts in _waits.Values) cts.Cancel();
            tasks = [.. _tasks.Values, .. _waitTasks];
        }
        await Task.WhenAll(tasks);
    }

    private async Task ExecuteRunAsync(Run run, CancellationTokenSource source)
    {
        var ct = source.Token;
        var keepContext = false;
        try
        {
            await ExecuteStepsAsync(run, ct);
        }
        catch (UsageLimitException limit) when (!ct.IsCancellationRequested)
        {
            // Not a failure: the run waits for the limit to reset and repeats the step that was stopped.
            RunContext? context;
            lock (_sync) _contexts.TryGetValue(run.Id, out context);
            try
            {
                await PauseAsync(run, context ?? new RunContext(run, ""), limit);
                keepContext = true;
            }
            catch (Exception ex)
            {
                Report($"could not pause run {run.Id}", ex);
                await TryStopRunningTasksAsync(run.Id);
                await TrySetStateAsync(run.Id, RunState.Failed, $"Usage limit: {limit.Message}");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryStopRunningTasksAsync(run.Id);
            await TrySetStateAsync(run.Id, RunState.Stopped, null);
        }
        catch (Exception ex)
        {
            Report($"run {run.Id} failed unexpectedly", ex);
            await TrySetStateAsync(run.Id, RunState.Failed, $"Unexpected error: {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                // A paused run may already have been resumed: its new execution owns these entries then.
                if (_running.TryGetValue(run.Id, out var current) && current == source)
                {
                    _running.Remove(run.Id);
                    _tasks.Remove(run.Id);
                }
                if (!keepContext) _contexts.Remove(run.Id);
            }
            _wake.Writer.TryWrite(true);
        }
    }

    private async Task ExecuteStepsAsync(Run run, CancellationToken ct)
    {
        // The run is already Running here: Queued -> Failed is not a legal transition.
        if (!run.Snapshot.IsIntact())
        {
            await SetStateAsync(run.Id, RunState.Failed, "PBI snapshot hash mismatch");
            return;
        }

        // Only a run without a repository works in <workRoot>\run-<id>; a repository run works in its worktree.
        var workDir = Path.Combine(workRoot, $"run-{run.Id}");
        if (run.Repo is null) Directory.CreateDirectory(workDir);
        // A run that resumes after a usage limit keeps its context: the worktree, the rules and the specification it had.
        RunContext? kept;
        lock (_sync) _paused.Remove(run.Id, out kept);
        // A proceed run starts with the specification copied to it; any other run has none until it is investigated.
        var context = kept ?? new RunContext(run, workDir);
        context.Run = run;
        context.Specification ??= await store.GetSpecificationAsync(run.Id);
        lock (_sync) _contexts[run.Id] = context;
        // A proceed run is never investigated: without its copied specification it would implement uninvestigated.
        if (run.ProceedsFrom is { } from && context.Specification is null)
        {
            await SetStateAsync(run.Id, RunState.Failed,
                $"Run proceeds from run #{from} but has no specification. Run cfactory proceed {from} again.");
            return;
        }
        var steps = new StepRunner(store, runner, workspaces, config, NotifyAsync);

        foreach (var step in pipelines.For(run))
        {
            ct.ThrowIfCancellationRequested();

            var end = await steps.RunAsync(step, context, ct);
            if (end is not null)
            {
                // Stop wins over a failure or a needs clarification recorded while the stop was landing.
                ct.ThrowIfCancellationRequested();
                await SetStateAsync(run.Id, end.State, end.Reason);
                return;
            }

            // A step may have recorded a branch, worktree or commit on the run: let the dashboard see it.
            var before = context.Run;
            var current = await store.GetRunAsync(run.Id) ?? before;
            context.Run = current;
            if (WorkspaceChanged(before, current)) await NotifyAsync(n => n.RunChangedAsync(current));
        }

        ct.ThrowIfCancellationRequested();
        await SetStateAsync(run.Id, RunState.Succeeded, null);
    }

    private static bool WorkspaceChanged(Run before, Run after) =>
        before.Branch != after.Branch
        || before.WorktreePath != after.WorktreePath
        || before.CommitSha != after.CommitSha
        || !(before.ChangedFiles ?? []).SequenceEqual(after.ChangedFiles ?? []);

    private async Task SetStateAsync(long runId, RunState state, string? reason)
    {
        var updated = await store.SetRunStateAsync(runId, state, reason);
        await NotifyAsync(n => n.RunChangedAsync(updated));
    }

    private async Task TrySetStateAsync(long runId, RunState state, string? reason)
    {
        try
        {
            await SetStateAsync(runId, state, reason);
        }
        catch (Exception ex)
        {
            // Store unavailable: nothing more this run can record; the loop must survive.
            Report($"could not record state {state} for run {runId}", ex);
        }
    }

    /// <summary>The task that was running when the run was stopped becomes Stopped. A store failure never keeps the run from stopping.</summary>
    private async Task TryStopRunningTasksAsync(long runId)
    {
        try
        {
            await TaskLoop.StopRunningTasksAsync(store, runId);
        }
        catch (Exception ex)
        {
            Report($"could not stop the running task of run {runId}", ex);
        }
    }

    // The dashboard link is best-effort: notifier failures never affect a run.
    private async Task NotifyAsync(Func<IRunNotifier, Task> call)
    {
        try
        {
            await call(notifier);
        }
        catch (Exception ex)
        {
            Report("notifier failed", ex);
        }
    }

    private void Report(string context, Exception ex)
    {
        try
        {
            onError?.Invoke(context, ex);
        }
        catch (Exception)
        {
            // The error sink must never affect the scheduler.
        }
    }
}
