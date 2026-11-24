using CFactory.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace CFactory.Dashboard;

/// <summary>
/// The factory connects here and pushes state. Browsers use Blazor's own circuit, not this hub.
/// Only the methods named in <see cref="HubContract"/> may exist as public hub methods.
/// </summary>
public sealed class FactoryHub(FactoryStateStore store) : Hub
{
    public Task FactoryState(FactoryStateDto state)
    {
        store.SetConnected(Context.ConnectionId, state);
        return Task.CompletedTask;
    }

    public Task RunChanged(RunDto run)
    {
        store.Apply(run);
        return Task.CompletedTask;
    }

    public Task OutputAppended(long runId, OutputEventDto output)
    {
        store.Append(runId, output);
        return Task.CompletedTask;
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        store.SetDisconnected(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
