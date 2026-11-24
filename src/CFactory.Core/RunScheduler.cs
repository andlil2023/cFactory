using System.Threading.Channels;

namespace CFactory.Core;

public sealed class RunScheduler(IRunStore store, IAgentRunner runner, IReadOnlyList<IStage> stages,
    FactoryConfig config, IRunNotifier notifier, string workRoot,
    Action<string, Exception>? onError = null, TimeSpan? passRetryDelay = null)
{
    private readonly TimeSpan _passRetryDelay = passRetryDelay ?? TimeSpan.FromSeconds(2);
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _sync = new();
    private readonly Dictionary<long, CancellationTokenSource> _running = [];
    private readonly Dictionary<long, Task> _tasks = [];

    public async Task<Run> SubmitAsync(string source, string title, string snapshotText)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title is required.", nameof(title));
        if (string.IsNullOrWhiteSpace(snapshotText)) throw new ArgumentException("Snapshot text is required.", nameof(snapshotText));

        var run = await store.AddRunAsync(source, title, PbiSnapshot.Create(snapshotText));
        await NotifyAsync(n => n.RunChangedAsync(run));
        _wake.Writer.TryWrite(true);
        return run;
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
                default:
                    return false;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await store.FailInterruptedRunsAsync("factory restarted");
            while (true)
            {
                var passFailed = false;
                try
                {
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

            var queued = (await store.ListRunsAsync())
                .Where(r => r.State == RunState.Queued)
                .OrderBy(r => r.Id)
                .Take(free)
                .ToList();

            foreach (var queuedRun in queued)
            {
                var run = await store.SetRunStateAsync(queuedRun.Id, RunState.Running);
                await NotifyAsync(n => n.RunChangedAsync(run));
                var cts = new CancellationTokenSource();
                lock (_sync)
                {
                    _running[run.Id] = cts;
                    _tasks[run.Id] = Task.Run(() => ExecuteRunAsync(run, cts.Token));
                }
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
            tasks = [.. _tasks.Values];
        }
        await Task.WhenAll(tasks);
    }

    private async Task ExecuteRunAsync(Run run, CancellationToken ct)
    {
        try
        {
            await ExecuteStagesAsync(run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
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
                _running.Remove(run.Id);
                _tasks.Remove(run.Id);
            }
            _wake.Writer.TryWrite(true);
        }
    }

    private async Task ExecuteStagesAsync(Run run, CancellationToken ct)
    {
        // The run is already Running here: Queued -> Failed is not a legal transition.
        if (!run.Snapshot.IsIntact())
        {
            await SetStateAsync(run.Id, RunState.Failed, "PBI snapshot hash mismatch");
            return;
        }

        var workDir = Path.Combine(workRoot, $"run-{run.Id}");
        Directory.CreateDirectory(workDir);

        foreach (var stage in stages)
        {
            ct.ThrowIfCancellationRequested();

            var model = config.ModelFor(stage.Role);
            var execution = await store.AddExecutionAsync(run.Id, stage.Name, stage.Role, model);
            await NotifyAsync(n => n.ExecutionChangedAsync(execution));

            var request = new AgentRequest(stage.Role, model, stage.BuildPrompt(run), workDir);
            AgentResult result;
            try
            {
                result = await runner.RunAsync(request, async output =>
                {
                    var stored = await store.AppendOutputAsync(execution.Id, output.Kind, output.Text);
                    await NotifyAsync(n => n.OutputAppendedAsync(run.Id, stored));
                }, ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                // Once stop was requested the run ends Stopped, whatever the runner threw.
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, 0, 0, null);
                ct.ThrowIfCancellationRequested();
                throw;
            }
            catch (Exception ex)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, 0, 0, ex.Message);
                await SetStateAsync(run.Id, RunState.Failed, $"Stage '{stage.Name}' failed: {ex.Message}");
                return;
            }

            if (ct.IsCancellationRequested)
            {
                // Stop landed while the runner was finishing (or it reported failure after being killed).
                await FinishExecutionAsync(execution.Id, ExecutionState.Stopped, result.InputTokens, result.OutputTokens, null);
                ct.ThrowIfCancellationRequested();
            }

            if (!result.Success)
            {
                await FinishExecutionAsync(execution.Id, ExecutionState.Failed, result.InputTokens, result.OutputTokens, result.Error);
                await SetStateAsync(run.Id, RunState.Failed, $"Stage '{stage.Name}' failed: {result.Error}");
                return;
            }

            await FinishExecutionAsync(execution.Id, ExecutionState.Succeeded, result.InputTokens, result.OutputTokens, null);
        }

        ct.ThrowIfCancellationRequested();
        await SetStateAsync(run.Id, RunState.Succeeded, null);
    }

    private async Task FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error)
    {
        var finished = await store.FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error);
        await NotifyAsync(n => n.ExecutionChangedAsync(finished));
    }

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
