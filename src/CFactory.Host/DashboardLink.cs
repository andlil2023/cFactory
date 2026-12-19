using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CFactory.Host;

/// <summary>
/// Connects out to the dashboard's SignalR hub and pushes factory state. A container cannot reach the host's
/// loopback, so the factory is the client. Notifier calls only queue work and return at once, whatever the
/// connection is doing; one sender loop sends the queue in order. While the link is down nothing is queued:
/// on every (re)connect the full state is sent first, which repairs anything missed. While connected the
/// dashboard is kept eventually consistent: a dropped or failed message makes the sender queue a fresh full state.
/// </summary>
/// <param name="retryInterval">Fixed delay between connection attempts; null uses 0, 2, 4, ... capped at 10 s.</param>
/// <param name="queueCapacity">Messages held while the sender is busy; further ones are dropped and repaired by a full-state resend.</param>
/// <param name="warnAfter">How long connecting must keep failing before it is worth a warning (the container is normally still starting); null uses 15 s.</param>
public sealed class DashboardLink(Uri dashboardUrl, IRunStore store, TimeSpan? retryInterval = null,
    ILogger<DashboardLink>? logger = null, int queueCapacity = 1000, TimeSpan? warnAfter = null)
    : BackgroundService, IRunNotifier
{
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultWarnAfter = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultResendDelay = TimeSpan.FromSeconds(2);

    private readonly ILogger _log = logger ?? NullLogger<DashboardLink>.Instance;
    private readonly DtoMapper _mapper = new();
    private readonly Channel<Func<CancellationToken, Task>> _queue = Channel.CreateBounded<Func<CancellationToken, Task>>(
        new BoundedChannelOptions(queueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite returns false when full (the Drop modes report true while dropping)
            SingleReader = true,
        });

    // Guards _accepting, _dirty and the check-and-write on the queue. Nothing awaits or does I/O under it.
    private readonly object _gate = new();
    private bool _accepting;
    private bool _dirty;
    private HubConnection? _connection;
    private CancellationTokenSource? _session;
    private bool _connectWarned; // only touched by the connect loop

    /// <summary>The shared run actions; set by FactoryApp.Build once the app exists. Until then actions report "not ready".</summary>
    public RunActions? Actions { get; set; }

    /// <summary>Store-scoped transient Pi activity reader supplied by the composed scheduler.</summary>
    public PiExecutionActivities? PiActivities { get; set; }

    private async Task<ExecutionActivityDto?> ReadExecutionActivityAsync(ExecutionActivityQuery? query)
    {
        if (query is null || query.RunId <= 0 || query.ExecutionId <= 0 || PiActivities is null) return null;
        var run = await store.GetRunAsync(query.RunId);
        if (run is not { State: RunState.Running, AgentBackend: AgentBackends.Pi }) return null;
        var executions = await store.ListExecutionsAsync(query.RunId);
        if (!executions.Any(e => e.Id == query.ExecutionId && e.RunId == query.RunId && e.State == ExecutionState.Running)) return null;
        var snapshot = PiActivities.GetSnapshot(query.ExecutionId);
        if (snapshot is null) return null;
        var phases = new[] { "tools", "waiting", "streaming", "backoff" };
        var phase = phases.Contains(snapshot.Phase) ? snapshot.Phase : null;
        var toolNames = new[] { "workspace_read", "workspace_search", "workspace_list", "workspace_edit", "workspace_write", "factory_check", "factory_test_results" };
        var tools = snapshot.ActiveTools is { Count: <= 64 } values && values.All(toolNames.Contains) ? values.ToArray() : null;
        return new(query.RunId, query.ExecutionId, phase, snapshot.PhaseStartedAt, snapshot.LastProgressAt,
            snapshot.LastHeartbeatAt, tools, snapshot.RetryAttempt is >= 0 ? snapshot.RetryAttempt : null,
            PiActivities.GetUtcNow(), Config?.Pi?.HeartbeatIntervalSeconds ?? PiConfig.DefaultHeartbeatIntervalSeconds,
            Config?.Pi?.ProviderSilenceWarningSeconds ?? PiConfig.DefaultProviderSilenceWarningSeconds);
    }

    /// <summary>The factory configuration, for the reviewer order and maxReviewRounds in the evidence; set by FactoryApp.Build.</summary>
    public FactoryConfig? Config
    {
        get => _mapper.Config;
        set => _mapper.Config = value;
    }

    private async Task<RunActionResultDto> ActAsync(Func<RunActions, Task<RunActionOutcome>> act, bool externalCompletion = false)
    {
        var actions = Actions;
        if (actions is null) return new RunActionResultDto(false, "The factory is not ready yet. Try again in a moment.");
        try
        {
            var outcome = await act(actions);
            var result = outcome.ToDto();
            return externalCompletion && outcome.Kind == RunActionKind.Refused
                ? result with { ExternalCompletionIneligible = true }
                : result;
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Dashboard action failed.");
            return new RunActionResultDto(false, $"The action failed: {ex.Message}");
        }
    }

    public Task RunChangedAsync(Run run)
    {
        Enqueue(async ct =>
        {
            // An earlier enqueue/retry notification can arrive after a hold change. Send the current queue state.
            var current = run.State == RunState.Queued ? await store.GetRunAsync(run.Id) ?? run : run;
            var executions = await store.ListExecutionsAsync(run.Id);
            var tasks = await store.ListTasksAsync(run.Id);
            await SendAsync(ct, HubContract.RunChanged, _mapper.ToDto(current, executions, tasks));
        });
        return Task.CompletedTask;
    }

    public Task ExecutionChangedAsync(AgentExecution execution)
    {
        // Model and token counts live on the run's DTO, so the owning run is sent again.
        Enqueue(async ct =>
        {
            var run = await store.GetRunAsync(execution.RunId);
            if (run is null) return;
            var executions = await store.ListExecutionsAsync(run.Id);
            var tasks = await store.ListTasksAsync(run.Id);
            await SendAsync(ct, HubContract.RunChanged, _mapper.ToDto(run, executions, tasks));
        });
        return Task.CompletedTask;
    }

    public Task OutputAppendedAsync(long runId, OutputEvent output)
    {
        var dto = _mapper.ToDto(output);
        Enqueue(ct => SendAsync(ct, HubContract.OutputAppended, runId, dto));
        return Task.CompletedTask;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connection = BuildConnection();
        _connection = connection;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!await ConnectAsync(connection, stoppingToken)) return;
                await RunSessionAsync(stoppingToken);
                // The dashboard closed the connection for good (it refuses a second factory while another is
                // connected): try again after a pause, silently.
                try { await Task.Delay(retryInterval ?? DefaultResendDelay, stoppingToken); }
                catch (OperationCanceledException) { return; }
            }
        }
        finally
        {
            StopAccepting();
            await connection.DisposeAsync();
        }
    }

    private HubConnection BuildConnection()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(dashboardUrl, HubContract.Path))
            .WithAutomaticReconnect(new RetryForever(retryInterval))
            .Build();
        // Matches the hub: a silent half-open connection is noticed within about 10 s on both ends.
        connection.KeepAliveInterval = HubContract.KeepAliveInterval;
        connection.ServerTimeout = HubContract.ClientTimeoutInterval;

        // Keep the existing completion's wire size unchanged; it can already be close to the hub limit.
        connection.On<long, RunDetailDto?>(HubContract.GetRunDetail, runId => _mapper.BuildDetailAsync(store, runId, includePolicy: false));
        connection.On<ExecutionActivityQuery, ExecutionActivityDto?>(HubContract.GetExecutionActivity,
            query => ReadExecutionActivityAsync(query));
        connection.On<RunPolicyChunkQuery, RunPolicyChunkDto?>(HubContract.GetRunPolicyChunk, ReadRunPolicyChunkAsync);
        connection.On<long, ExternalCompletionMarkerDto?>(HubContract.GetExternalCompletion, id =>
            store is IExternalCompletionStore reports ? DtoMapper.GetExternalCompletionMarkerAsync(reports, id)
                : Task.FromResult<ExternalCompletionMarkerDto?>(null));
        connection.On<ExternalCompletionPageQuery, ExternalCompletionPageDto?>(HubContract.ListExternalCompletionRevisions,
            async query => store is IExternalCompletionStore reports && query is not null
                ? await DtoMapper.ListExternalCompletionRevisionsAsync(reports, query) : null);
        // Bound each completion message even for a single very large note. SignalR JSON sends bytes as base64.
        const int noteChunkBytes = 32 * 1024;
        connection.On<ExternalCompletionNoteQuery, byte[]?>(HubContract.GetExternalCompletionNoteChunk,
            query => store is IExternalCompletionStore reports && query is not null
                ? reports.ReadExternalCompletionNoteChunkAsync(query.RunId, query.RevisionId, query.Offset, noteChunkBytes)
                : Task.FromResult<byte[]?>(null));
        connection.On<long, ExternalCompletionRequest?, RunActionResultDto>(HubContract.SetExternalCompletion,
            (id, request) => ActAsync(a => a.SetExternalCompletionAsync(id, request), externalCompletion: true));
        connection.On<long, ScorecardDto?>(HubContract.GetScorecard, runId => MetricsMapper.GetScorecardAsync(store, runId));
        connection.On<MetricsQuery, MetricsDto>(HubContract.GetMetrics, query => MetricsMapper.GetMetricsAsync(store, query ?? new MetricsQuery()));
        connection.On<MetricsQuery, ReliabilityLinkReportDto>(HubContract.GetReliabilityReport,
            query => ReliabilityMapper.GetLinkedReportAsync(store as IReliabilityReader, query ?? new MetricsQuery()));
        connection.On<ReliabilityCaseQuery, ReliabilityCasePageDto>(HubContract.GetReliabilityCases,
            query => ReliabilityCases.GetLinkedAsync(store as IReliabilityReader, query));
        connection.On<TaskTimelineQuery, TaskTimelineDto?>(HubContract.GetTaskTimeline,
            query => TaskTimelineMapper.GetLinkedAsync(store as ITaskTimelineReader, _mapper, query));
        connection.On<long, RunActionResultDto>(HubContract.StopRun, id => ActAsync(a => a.StopAsync(id)));
        connection.On<long, RunActionResultDto>(HubContract.HoldRun, id => ActAsync(a => a.SetRunHeldAsync(id, true)));
        connection.On<long, RunActionResultDto>(HubContract.UnholdRun, id => ActAsync(a => a.SetRunHeldAsync(id, false)));
        connection.On<long, RunActionResultDto>(HubContract.ResumeRun, id => ActAsync(a => a.ResumeAsync(id)));
        connection.On<long, FixRequest, RunActionResultDto>(HubContract.FixRun, (id, request) => ActAsync(a => a.FixAsync(id, request)));
        connection.On<long, AcceptRequest, RunActionResultDto>(HubContract.AcceptRun, (id, request) => ActAsync(a => a.AcceptAsync(id, request?.Note)));
        connection.On<long, RetryRequest, RunActionResultDto>(HubContract.RetryRun, (id, request) => ActAsync(a => a.RetryAsync(id, request?.Note, request?.Mode, request?.Source, request?.Model)));
        connection.On<long, UnblockRequest, RunActionResultDto>(HubContract.UnblockRun, (id, request) => ActAsync(a => a.UnblockAsync(id, request?.Note)));
        connection.On<long, RunActionResultDto>(HubContract.ProceedRun, id => ActAsync(a => a.ProceedAsync(id)));
        connection.On<long, RunActionResultDto>(HubContract.CleanRun, id => ActAsync(a => a.CleanAsync(id)));
        connection.On<long, RunActionResultDto>(HubContract.OpenPullRequest, id => ActAsync(a => a.OpenPullRequestAsync(id)));
        connection.Reconnecting += _ =>
        {
            StopAccepting();
            _log.LogWarning("Dashboard link lost; reconnecting in the background.");
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            Resync();
            _log.LogInformation("Dashboard link reconnected.");
            return Task.CompletedTask;
        };
        // Reached only when automatic reconnect ends, which it does not unless the connection is stopped.
        connection.Closed += _ =>
        {
            StopAccepting();
            try { _session?.Cancel(); } catch (ObjectDisposedException) { }
            return Task.CompletedTask;
        };
        return connection;
    }

    private async Task<RunPolicyChunkDto?> ReadRunPolicyChunkAsync(RunPolicyChunkQuery? query)
    {
        if (query is null || query.Offset < 0 || query.Offset > 0 && query.Revision is null) return null;
        var detail = await DtoMapper.BuildPolicyDetailAsync(store, query.RunId);
        if (detail is null) return null;

        // The dashboard may page without a server-side transfer cache. Reject a continuation if the
        // evidence changed rather than splicing different versions into one response.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(detail);
        var revision = Convert.ToHexString(SHA256.HashData(bytes));
        if (query.Offset >= bytes.Length || query.Revision is not null && query.Revision != revision) return null;
        var length = Math.Min(RunPolicyChunkDto.MaxBytes, bytes.Length - query.Offset);
        return new(revision, bytes.AsSpan(query.Offset, length).ToArray(), query.Offset + length == bytes.Length);
    }

    /// <summary>
    /// Retries until connected; false when cancelled first. Stays silent while the dashboard is merely starting:
    /// one warning (no stack trace) once failing has lasted <c>warnAfter</c>, and one line on recovery only if that warning was shown.
    /// </summary>
    private async Task<bool> ConnectAsync(HubConnection connection, CancellationToken ct)
    {
        var failingSince = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await connection.StartAsync(ct);
                if (_connectWarned)
                {
                    _connectWarned = false;
                    _log.LogInformation("Dashboard link connected to {Url}.", dashboardUrl);
                }
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception)
            {
                if (!_connectWarned && DateTime.UtcNow - failingSince > (warnAfter ?? DefaultWarnAfter))
                {
                    _connectWarned = true;
                    _log.LogWarning("Dashboard link cannot reach the dashboard at {Url}; retrying in the background.", dashboardUrl);
                }
            }
            try
            {
                await Task.Delay(retryInterval ?? MaxRetryDelay, ct);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
        return false;
    }

    /// <summary>Sends the queue until the connection closes for good or the service stops.</summary>
    private async Task RunSessionAsync(CancellationToken stoppingToken)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _session = session;
        Resync();
        try
        {
            await foreach (var send in _queue.Reader.ReadAllAsync(session.Token))
            {
                try
                {
                    await send(session.Token);
                }
                catch (OperationCanceledException) when (session.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (_connection?.State == HubConnectionState.Connected)
                    {
                        // Not a dropped connection (for example a store read failed): repair with a fresh full state,
                        // spaced out so a persistent failure cannot spin.
                        _log.LogWarning(ex, "Sending to the dashboard failed; resending full state.");
                        await Task.Delay(retryInterval ?? DefaultResendDelay, session.Token);
                        RequeueState();
                    }
                    // Otherwise the connection dropped mid-send: the resync after reconnecting repairs the dashboard.
                    continue;
                }
                bool dirty;
                lock (_gate) dirty = _dirty;
                if (dirty) RequeueState();
            }
        }
        catch (OperationCanceledException)
        {
            // Session over: stopping, or the connection closed.
        }
        finally
        {
            StopAccepting();
            _session = null;
        }
    }

    /// <summary>On (re)connect: drops anything queued, puts the full state first, then starts accepting.</summary>
    private void Resync()
    {
        lock (_gate)
        {
            Drain();
            _dirty = false;
            _queue.Writer.TryWrite(SendStateAsync);
            _accepting = true;
        }
    }

    /// <summary>While connected: replaces the queue with a fresh full state (after a drop or a failed send).</summary>
    private void RequeueState()
    {
        lock (_gate)
        {
            if (!_accepting) return;
            Drain();
            _dirty = false;
            _queue.Writer.TryWrite(SendStateAsync);
        }
    }

    private void StopAccepting()
    {
        lock (_gate)
        {
            _accepting = false;
            _dirty = false;
            Drain();
        }
    }

    private void Enqueue(Func<CancellationToken, Task> send)
    {
        // Never blocks and never throws: when down the message is dropped; when full it is dropped and the
        // sender repairs the dashboard with a full state once it catches up.
        lock (_gate)
        {
            if (!_accepting) return;
            if (!_queue.Writer.TryWrite(send)) _dirty = true;
        }
    }

    private void Drain()
    {
        while (_queue.Reader.TryRead(out _)) { }
    }

    private async Task SendStateAsync(CancellationToken ct)
    {
        var dtos = new List<RunDto>();
        foreach (var run in await store.ListRunsAsync())
            dtos.Add(_mapper.ToDto(run, await store.ListExecutionsAsync(run.Id), await store.ListTasksAsync(run.Id)));
        await SendAsync(ct, HubContract.FactoryState, new FactoryStateDto(Environment.MachineName, dtos));
    }

    private Task SendAsync(CancellationToken ct, string method, object? arg1) =>
        _connection!.SendAsync(method, arg1, ct);

    private Task SendAsync(CancellationToken ct, string method, object? arg1, object? arg2) =>
        _connection!.SendAsync(method, arg1, arg2, ct);

    private sealed class RetryForever(TimeSpan? fixedDelay) : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
            fixedDelay ?? TimeSpan.FromSeconds(Math.Min(MaxRetryDelay.TotalSeconds, retryContext.PreviousRetryCount * 2));
    }
}
