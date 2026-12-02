using CFactory.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace CFactory.Dashboard;

/// <summary>In-memory picture of the factory, fed by <see cref="FactoryHub"/>. Nothing here is durable.</summary>
public sealed class FactoryStateStore(IHubContext<FactoryHub>? hub = null, ILogger<FactoryStateStore>? logger = null)
    : IRunDetailSource, IRunActionSource, IMetricsSource
{
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DetailTimeout = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly Dictionary<long, RunDto> _runs = [];
    private string? _connectionId;
    private string? _machineName;
    private long _generation;

    /// <summary>The SignalR connection id of the connected factory, null when none is connected.</summary>
    public string? ConnectionId
    {
        get { lock (_lock) return _connectionId; }
    }

    public bool FactoryConnected
    {
        get { lock (_lock) return _connectionId is not null; }
    }

    /// <summary>Counts accepted factory connections (first or reconnect, and each full state the current connection resends). Never decreases; disconnects do not change it.</summary>
    public long ConnectionGeneration
    {
        get { lock (_lock) return _generation; }
    }

    public string? MachineName
    {
        get { lock (_lock) return _machineName; }
    }

    /// <summary>Queued runs, oldest first.</summary>
    public IReadOnlyList<RunDto> Queue => Snapshot(r => r.State == "Queued", r => r.CreatedAt, descending: false);

    /// <summary>Running, paused and review-failed runs, oldest first.</summary>
    public IReadOnlyList<RunDto> Active => Snapshot(r => r.State is "Running" or "Paused" or "ReviewFailed" or "Blocked", r => r.StartedAt ?? r.CreatedAt, descending: false);

    /// <summary>Succeeded, failed, stopped and needs-clarification runs, newest first.</summary>
    public IReadOnlyList<RunDto> Finished =>
        Snapshot(r => r.State is "Succeeded" or "Failed" or "Stopped" or "NeedsClarification", r => r.FinishedAt ?? r.CreatedAt, descending: true);

    public event Action? Changed;
    public event Action<long, OutputEventDto>? OutputAppended;

    /// <summary>
    /// Accepts the full state when no factory is connected or it comes from the current connection, and replaces
    /// everything held. A different connection while one is still open is refused (false) and changes nothing.
    /// </summary>
    public bool SetConnected(string connectionId, FactoryStateDto state)
    {
        lock (_lock)
        {
            if (_connectionId is not null && _connectionId != connectionId) return false;
            _connectionId = connectionId;
            _generation++;
            _machineName = state.MachineName;
            _runs.Clear();
            foreach (var run in state.Runs) _runs[run.Id] = run;
        }
        RaiseChanged();
        return true;
    }

    /// <summary>True when <paramref name="connectionId"/> is the factory connection currently held.</summary>
    public bool IsCurrent(string connectionId)
    {
        lock (_lock) return _connectionId == connectionId;
    }

    /// <summary>Keeps the last known runs. Ignored when the connection is not the current one.</summary>
    public void SetDisconnected(string connectionId)
    {
        lock (_lock)
        {
            if (_connectionId != connectionId) return;
            _connectionId = null;
        }
        RaiseChanged();
    }

    public void Apply(RunDto run)
    {
        lock (_lock) _runs[run.Id] = run;
        RaiseChanged();
    }

    public void Append(long runId, OutputEventDto output)
    {
        foreach (var handler in OutputAppended?.GetInvocationList() ?? [])
        {
            try { ((Action<long, OutputEventDto>)handler)(runId, output); }
            catch (Exception ex) { logger?.LogDebug(ex, "An output subscriber failed."); }
        }
    }

    // Each subscriber runs on its own: a failing one (a disposed component, say) must not starve the others
    // or surface in the hub method that raised the event.
    private void RaiseChanged()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
        {
            try { ((Action)handler)(); }
            catch (Exception ex) { logger?.LogDebug(ex, "A change subscriber failed."); }
        }
    }

    /// <summary>Asks the connected factory for a run's detail. Null when no factory is connected, the run is unknown or the factory does not answer.</summary>
    public async Task<RunDetailDto?> GetRunDetailAsync(long runId)
    {
        string? connectionId;
        lock (_lock) connectionId = _connectionId;
        if (connectionId is null || hub is null) return null;

        try
        {
            using var timeout = new CancellationTokenSource(DetailTimeout);
            return await hub.Clients.Client(connectionId)
                .InvokeAsync<RunDetailDto?>(HubContract.GetRunDetail, runId, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or HubException or IOException)
        {
            // The factory went away or did not answer: the page shows "not available".
            return null;
        }
    }

    public Task<ScorecardDto?> GetScorecardAsync(long runId) => InvokeQueryAsync<ScorecardDto?>(HubContract.GetScorecard, runId);

    public Task<MetricsDto?> GetMetricsAsync(MetricsQuery query) => InvokeQueryAsync<MetricsDto?>(HubContract.GetMetrics, query);

    private async Task<T?> InvokeQueryAsync<T>(string method, object argument)
    {
        string? connectionId;
        lock (_lock) connectionId = _connectionId;
        if (connectionId is null || hub is null) return default;

        try
        {
            using var timeout = new CancellationTokenSource(DetailTimeout);
            return await hub.Clients.Client(connectionId).InvokeAsync<T>(method, argument, timeout.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or HubException or IOException)
        {
            return default;
        }
    }

    public Task<RunActionResultDto> StopRunAsync(long runId) => InvokeActionAsync(HubContract.StopRun, runId);
    public Task<RunActionResultDto> HoldRunAsync(long runId) => InvokeActionAsync(HubContract.HoldRun, runId);
    public Task<RunActionResultDto> UnholdRunAsync(long runId) => InvokeActionAsync(HubContract.UnholdRun, runId);
    public Task<RunActionResultDto> ResumeRunAsync(long runId) => InvokeActionAsync(HubContract.ResumeRun, runId);
    public Task<RunActionResultDto> ProceedRunAsync(long runId) => InvokeActionAsync(HubContract.ProceedRun, runId);
    public Task<RunActionResultDto> CleanRunAsync(long runId) => InvokeActionAsync(HubContract.CleanRun, runId);
    public Task<RunActionResultDto> OpenPullRequestAsync(long runId) => InvokeActionAsync(HubContract.OpenPullRequest, runId);

    public Task<RunActionResultDto> FixRunAsync(long runId, FixRequest request) => InvokeActionAsync(HubContract.FixRun, runId, request);
    public Task<RunActionResultDto> AcceptRunAsync(long runId, AcceptRequest request) => InvokeActionAsync(HubContract.AcceptRun, runId, request);

    public Task<RunActionResultDto> RetryRunAsync(long runId, RetryRequest request) => InvokeActionAsync(HubContract.RetryRun, runId, request);

    public Task<RunActionResultDto> UnblockRunAsync(long runId, UnblockRequest request) => InvokeActionAsync(HubContract.UnblockRun, runId, request);

    private Task<RunActionResultDto> InvokeActionAsync(string method, long runId) => InvokeActionAsync(method, runId, null);

    private async Task<RunActionResultDto> InvokeActionAsync(string method, long runId, object? argument)
    {
        string? connectionId;
        lock (_lock) connectionId = _connectionId;
        if (connectionId is null || hub is null)
            return new RunActionResultDto(false, "Factory not connected.");

        try
        {
            using var timeout = new CancellationTokenSource(ActionTimeout);
            var client = hub.Clients.Client(connectionId);
            var result = argument is null
                ? await client.InvokeAsync<RunActionResultDto?>(method, runId, timeout.Token)
                : await client.InvokeAsync<RunActionResultDto?>(method, runId, argument, timeout.Token);
            return result ?? new RunActionResultDto(false, "The factory sent no answer.");
        }
        catch (OperationCanceledException)
        {
            return new RunActionResultDto(false,
                "The factory did not answer in time. The action may still finish; the page will show its effect.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or HubException or IOException)
        {
            return new RunActionResultDto(false, "The factory is not connected or the connection was lost.");
        }
    }

    private List<RunDto> Snapshot<TKey>(Func<RunDto, bool> include, Func<RunDto, TKey> key, bool descending)
    {
        lock (_lock)
        {
            var runs = _runs.Values.Where(include);
            return descending
                ? [.. runs.OrderByDescending(key).ThenByDescending(r => r.Id)]
                : [.. runs.OrderBy(key).ThenBy(r => r.Id)];
        }
    }
}
