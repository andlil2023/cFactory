using CFactory.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;

namespace CFactory.Dashboard;

/// <summary>
/// The factory connects here and pushes state. Browsers use Blazor's own circuit, not this hub.
/// Only the methods named in <see cref="HubContract"/> may exist as public hub methods.
/// </summary>
public sealed class FactoryHub(FactoryStateStore store, ILogger<FactoryHub> logger) : Hub
{
    public Task FactoryState(FactoryStateDto state)
    {
        if (!store.SetConnected(Context.ConnectionId, state))
        {
            // One factory at a time: a second connection must not take over while the first is still open.
            logger.LogWarning("Refused a second factory connection ({ConnectionId}) while one is connected.", Context.ConnectionId);
            Context.Abort();
        }
        return Task.CompletedTask;
    }

    public Task RunChanged(RunDto run)
    {
        if (store.IsCurrent(Context.ConnectionId)) store.Apply(run);
        return Task.CompletedTask;
    }

    public Task OutputAppended(long runId, OutputEventDto output)
    {
        if (store.IsCurrent(Context.ConnectionId)) store.Append(runId, output);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        store.SetDisconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
