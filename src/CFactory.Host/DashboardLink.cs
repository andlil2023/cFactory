using System.Threading.Channels;
using CFactory.Contracts;
using CFactory.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;

namespace CFactory.Host;

/// <summary>
/// Connects out to the dashboard's SignalR hub and pushes factory state. A container cannot reach the host's
/// loopback, so the factory is the client. Notifier calls only queue work and return at once, whatever the
/// connection is doing; one sender loop sends the queue in order. While the link is down nothing is queued:
/// on every (re)connect the full state is sent first, which repairs anything missed.
/// </summary>
/// <param name="retryInterval">Fixed delay between connection attempts; null uses 0, 2, 4, ... capped at 10 s.</param>
public sealed class DashboardLink(Uri dashboardUrl, IRunStore store, TimeSpan? retryInterval = null)
    : BackgroundService, IRunNotifier
{
    private const int QueueCapacity = 1000;
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(10);

    private readonly DtoMapper _mapper = new();
    private readonly Channel<Func<CancellationToken, Task>> _queue = Channel.CreateBounded<Func<CancellationToken, Task>>(
        new BoundedChannelOptions(QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
        });
    private HubConnection? _connection;
    private volatile bool _accepting;
    private CancellationTokenSource? _session;

    public Task RunChangedAsync(Run run)
    {
        Enqueue(async ct =>
        {
            var executions = await store.ListExecutionsAsync(run.Id);
            await SendAsync(ct, HubContract.RunChanged, _mapper.ToDto(run, executions));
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
            await SendAsync(ct, HubContract.RunChanged, _mapper.ToDto(run, executions));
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
            }
        }
        finally
        {
            _accepting = false;
            Drain();
            await connection.DisposeAsync();
        }
    }

    private HubConnection BuildConnection()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(dashboardUrl, HubContract.Path))
            .WithAutomaticReconnect(new RetryForever(retryInterval))
            .Build();

        connection.On<long, RunDetailDto?>(HubContract.GetRunDetail, runId => _mapper.BuildDetailAsync(store, runId));
        connection.Reconnecting += _ =>
        {
            _accepting = false;
            Drain();
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            Resync();
            return Task.CompletedTask;
        };
        // Reached only when automatic reconnect ends, which it does not unless the connection is stopped.
        connection.Closed += _ =>
        {
            _accepting = false;
            Drain();
            try { _session?.Cancel(); } catch (ObjectDisposedException) { }
            return Task.CompletedTask;
        };
        return connection;
    }

    /// <summary>Retries until connected; false when cancelled first.</summary>
    private async Task<bool> ConnectAsync(HubConnection connection, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await connection.StartAsync(ct);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception)
            {
                // Dashboard not up yet: keep trying in the background.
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
                catch (Exception)
                {
                    // Connection dropped mid-send: the resync after reconnecting repairs the dashboard.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Session over: stopping, or the connection closed.
        }
        finally
        {
            _accepting = false;
            Drain();
            _session = null;
        }
    }

    /// <summary>Starts accepting and puts the full state ahead of everything queued afterwards.</summary>
    private void Resync()
    {
        Drain();
        _queue.Writer.TryWrite(async ct =>
        {
            var dtos = new List<RunDto>();
            foreach (var run in await store.ListRunsAsync())
                dtos.Add(_mapper.ToDto(run, await store.ListExecutionsAsync(run.Id)));
            await SendAsync(ct, HubContract.FactoryState, new FactoryStateDto(Environment.MachineName, dtos));
        });
        _accepting = true;
    }

    private void Enqueue(Func<CancellationToken, Task> send)
    {
        // Never blocks and never throws: when down or full the message is dropped.
        if (_accepting) _queue.Writer.TryWrite(send);
    }

    private void Drain()
    {
        while (_queue.Reader.TryRead(out _)) { }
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
