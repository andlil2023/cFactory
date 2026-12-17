using System.Text;
using System.Text.Json;
using CFactory.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace CFactory.Dashboard;

/// <summary>In-memory picture of the factory, fed by <see cref="FactoryHub"/>. Nothing here is durable.</summary>
public sealed class FactoryStateStore(IHubContext<FactoryHub>? hub = null, ILogger<FactoryStateStore>? logger = null)
    : IRunDetailSource, IRunActionSource, IMetricsSource, IReliabilitySource, ITaskTimelineSource, IReliabilityMetricsSource
{
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DetailTimeout = TimeSpan.FromSeconds(15);

    private readonly object _lock = new();
    private readonly Dictionary<long, RunDto> _runs = [];
    private string? _connectionId;
    private string? _machineName;
    private long _generation;
    private long _connectionEpoch;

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

    internal (long Generation, bool Connected) ConnectionSnapshot
    {
        get { lock (_lock) return (_generation, _connectionId is not null); }
    }

    // A full-state resend invalidates rendered action callbacks without replacing the connection.
    internal (long Generation, long Epoch) ConnectionVersion
    {
        get { lock (_lock) return (_generation, _connectionEpoch); }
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
            if (_connectionId is null) _connectionEpoch++;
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

    /// <summary>Reads transient activity from the current factory connection; stale or mismatched replies are discarded.</summary>
    public async Task<ExecutionActivityDto?> GetExecutionActivityAsync(long runId, long executionId, CancellationToken cancellationToken = default)
    {
        string? connectionId;
        long generation, epoch;
        lock (_lock)
        {
            connectionId = _connectionId;
            generation = _generation;
            epoch = _connectionEpoch;
        }
        if (connectionId is null || hub is null || runId <= 0 || executionId <= 0 || !IsCurrentVersion()) return null;

        bool IsCurrentVersion()
        {
            lock (_lock) return _connectionId == connectionId && _generation == generation && _connectionEpoch == epoch;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(DetailTimeout);
            var response = await hub.Clients.Client(connectionId).InvokeAsync<ExecutionActivityDto?>(
                HubContract.GetExecutionActivity, new ExecutionActivityQuery(runId, executionId), timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return IsCurrentVersion() && response is { RunId: var rid, ExecutionId: var eid } && rid == runId && eid == executionId
                ? response : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or HubException or IOException)
        {
            return null;
        }
    }

    // Decode the optional policy projection off the UI dispatcher. A failed or unsupported policy read
    // cannot affect the separate detail response, and chunks never span factory connections.
    public Task<RunPolicyDetailDto?> GetRunPolicyAsync(long runId, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        string? connectionId;
        long generation;
        lock (_lock) (connectionId, generation) = (_connectionId, _generation);
        if (connectionId is null || hub is null) return null;

        bool IsSameConnection()
        {
            lock (_lock) return _connectionId == connectionId && _generation == generation;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(DetailTimeout);
            using var bytes = new MemoryStream();
            string? revision = null;
            while (IsSameConnection())
            {
                timeout.Token.ThrowIfCancellationRequested();
                var chunk = await hub.Clients.Client(connectionId).InvokeAsync<RunPolicyChunkDto?>(HubContract.GetRunPolicyChunk,
                    new RunPolicyChunkQuery(runId, (int)bytes.Length, revision), timeout.Token);
                if (chunk is not { Bytes.Length: > 0 and <= RunPolicyChunkDto.MaxBytes } || string.IsNullOrEmpty(chunk.Revision)
                    || (revision is not null && revision != chunk.Revision) || bytes.Length + chunk.Bytes.Length > int.MaxValue)
                    return null;
                revision = chunk.Revision;
                bytes.Write(chunk.Bytes);
                if (!chunk.IsLast) continue;

                var detail = JsonSerializer.Deserialize<RunPolicyDetailDto>(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
                return detail?.RunId == runId && !timeout.IsCancellationRequested && IsSameConnection() ? detail : null;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or HubException or IOException or JsonException)
        {
            // Missing policy evidence is not an empty inclusion or a delivery claim.
        }
        return null;
    });

    public Task<ScorecardDto?> GetScorecardAsync(long runId) => InvokeQueryAsync<ScorecardDto?>(HubContract.GetScorecard, runId);

    public Task<MetricsDto?> GetMetricsAsync(MetricsQuery query) => InvokeQueryAsync<MetricsDto?>(HubContract.GetMetrics, query);

    public Task<ExternalCompletionHistoryDto?> GetExternalCompletionAsync(long runId, long connectionGeneration,
        CancellationToken cancellationToken) => Task.Run(() => ReadExternalCompletionAsync(runId, connectionGeneration, cancellationToken));

    // Keep note assembly/decoding off the UI dispatcher, and never stitch together responses from different factories.
    private async Task<ExternalCompletionHistoryDto?> ReadExternalCompletionAsync(long runId, long generation,
        CancellationToken cancellationToken)
    {
        string? connectionId;
        lock (_lock) connectionId = _generation == generation ? _connectionId : null;
        if (connectionId is null || hub is null) return null;

        bool IsSameConnection()
        {
            lock (_lock) return _connectionId == connectionId && _generation == generation;
        }

        async Task<T?> QueryAsync<T>(string method, object argument) where T : class
        {
            if (cancellationToken.IsCancellationRequested || !IsSameConnection()) return null;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(DetailTimeout);
            var response = await hub.Clients.Client(connectionId).InvokeAsync<T?>(method, argument, timeout.Token);
            return !cancellationToken.IsCancellationRequested && IsSameConnection() ? response : null;
        }

        try
        {
            var marker = await QueryAsync<ExternalCompletionMarkerDto>(HubContract.GetExternalCompletion, runId);
            if (marker is null || marker.RunId != runId) return null;
            if (marker.LatestRevisionId is not long through)
                return marker.Reported ? null : new(runId, []);

            var revisions = new List<ExternalCompletionRevisionDto>();
            var after = 0L;
            while (after < through)
            {
                var page = await QueryAsync<ExternalCompletionPageDto>(HubContract.ListExternalCompletionRevisions,
                    new ExternalCompletionPageQuery(runId, after, through));
                if (page is null || page.Revisions is not { Count: > 0 } headers) return null;
                foreach (var header in headers)
                {
                    if (header.Id <= after || header.Id > through) return null;
                    string? note = null;
                    if (header.NoteUtf8Length is int length)
                    {
                        if (length <= 0) return null;
                        using var bytes = new MemoryStream();
                        var offset = 0;
                        while (offset < length)
                        {
                            var chunk = await QueryAsync<byte[]>(HubContract.GetExternalCompletionNoteChunk,
                                new ExternalCompletionNoteQuery(runId, header.Id, offset));
                            if (chunk is null || chunk.Length == 0 || chunk.Length > length - offset) return null;
                            bytes.Write(chunk);
                            offset += chunk.Length;
                        }
                        note = new UTF8Encoding(false, true).GetString(bytes.GetBuffer(), 0, length);
                    }
                    revisions.Add(new(header.Id, header.Reported, note, header.CreatedAt));
                    after = header.Id;
                }
                if (after == through)
                    return page.NextAfterRevisionId is null && revisions[^1].Reported == marker.Reported
                        ? new(runId, revisions.AsReadOnly()) : null;
                if (page.NextAfterRevisionId != after) return null;
            }
            return null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or HubException or IOException or DecoderFallbackException)
        {
            return null;
        }
    }

    public Task<RunActionResultDto> SetExternalCompletionAsync(long runId, long connectionGeneration,
        ExternalCompletionRequest request) => Task.Run(() =>
            InvokeActionAsync(HubContract.SetExternalCompletion, runId, request, connectionGeneration));

    public Task<TaskTimelineDto?> GetTaskTimelineAsync(TaskTimelineQuery query, long connectionGeneration,
        CancellationToken cancellationToken) => Task.Run(async () =>
    {
        string? connectionId;
        lock (_lock) connectionId = _generation == connectionGeneration ? _connectionId : null;
        if (connectionId is null || hub is null) throw new InvalidOperationException("Factory connection unavailable.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DetailTimeout);
        var response = await hub.Clients.Client(connectionId)
            .InvokeAsync<TaskTimelineDto?>(HubContract.GetTaskTimeline, query, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_connectionId != connectionId || _generation != connectionGeneration)
                throw new InvalidOperationException("Factory connection changed.");
        }
        if (response is not null && response.Target != query)
            throw new InvalidOperationException("Factory returned a different task timeline.");
        return response;
    }, cancellationToken);

    public async Task<ReliabilityLinkReportDto> GetReliabilityReportAsync(MetricsQuery query, long generation,
        CancellationToken cancellationToken)
    {
        var response = await InvokeReliabilityAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport, query,
            generation, cancellationToken).ConfigureAwait(false);
        return response.Query == query ? response : throw new InvalidOperationException("Factory returned a different report.");
    }

    public async Task<ReliabilityCasePageDto> GetReliabilityCasesAsync(ReliabilityCaseQuery query, long generation,
        CancellationToken cancellationToken)
    {
        var response = await InvokeReliabilityAsync<ReliabilityCasePageDto>(HubContract.GetReliabilityCases, query,
            generation, cancellationToken).ConfigureAwait(false);
        return response.Query == (query with { PageSize = Math.Min(100, query.PageSize) })
            ? response : throw new InvalidOperationException("Factory returned a different case page.");
    }

    private Task<T> InvokeReliabilityAsync<T>(string method, object query, long generation,
        CancellationToken cancellationToken) where T : class => Task.Run(async () =>
    {
        string? connectionId;
        lock (_lock) connectionId = _generation == generation ? _connectionId : null;
        if (connectionId is null || hub is null) throw new InvalidOperationException("Factory connection unavailable.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(DetailTimeout);
        var response = await hub.Clients.Client(connectionId).InvokeAsync<T?>(method, query, timeout.Token);
        timeout.Token.ThrowIfCancellationRequested();
        lock (_lock)
        {
            if (_connectionId != connectionId || _generation != generation)
                throw new InvalidOperationException("Factory connection changed.");
        }
        return response ?? throw new InvalidOperationException("The factory sent no answer.");
    }, cancellationToken);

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

    private async Task<RunActionResultDto> InvokeActionAsync(string method, long runId, object? argument,
        long? expectedGeneration = null)
    {
        string? connectionId;
        lock (_lock) connectionId = expectedGeneration is null || expectedGeneration == _generation ? _connectionId : null;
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
