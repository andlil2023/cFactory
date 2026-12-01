using CFactory.Core;
using Microsoft.Extensions.Hosting;

namespace CFactory.Host;

/// <summary>
/// Syncs the non-final factory pull requests every <see cref="FactoryConfig.PrSyncMinutes"/> minutes, one at a time, on its
/// own background loop (not the RunScheduler loop). With 0 it never runs. Before each pull request a tick stops when any
/// run is Paused or the shared <see cref="PullRequestGate"/> is busy; the next tick tries again.
/// </summary>
public sealed class PrSyncScheduler(IRunStore store, PullRequestSyncService sync, PullRequestGate gate, FactoryConfig config,
    TimeProvider time, Action<string>? log = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (config.PrSyncMinutes <= 0) return;
        var interval = TimeSpan.FromMinutes(config.PrSyncMinutes);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, time, stoppingToken);
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log?.Invoke($"Pull request sync tick failed: {ex.Message}".ReplaceLineEndings(" "));
            }
        }
    }

    /// <summary>One scheduled pass. Returns the number of pull requests it synced.</summary>
    public async Task<int> TickAsync(CancellationToken ct = default)
    {
        var ids = (await store.ListRunsAsync())
            .Where(r => r.PullRequestId is not null && PullRequestSyncService.EligibilityError(r) is null)
            .Select(r => r.Id).Order().ToList();
        var count = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (gate.IsBusy) break;
            if ((await store.ListRunsAsync()).Any(r => r.State == RunState.Paused)) break;
            if (await store.GetPrOutcomeAsync(id) is { Final: true }) continue;
            using var held = gate.TryEnter();
            if (held is null) break;
            await sync.SyncRunUnderGateAsync(id, ct);
            count++;
        }
        return count;
    }
}
