using CFactory.Core;

namespace CFactory.Host;

/// <summary>Fans each notification out to every notifier; one failing notifier never blocks the others.</summary>
public sealed class CompositeNotifier(IEnumerable<IRunNotifier> notifiers) : IRunNotifier
{
    private readonly IReadOnlyList<IRunNotifier> _notifiers = [.. notifiers];

    public Task RunChangedAsync(Run run) => FanOutAsync(n => n.RunChangedAsync(run));

    public Task ExecutionChangedAsync(AgentExecution execution) => FanOutAsync(n => n.ExecutionChangedAsync(execution));

    public Task OutputAppendedAsync(long runId, OutputEvent output) => FanOutAsync(n => n.OutputAppendedAsync(runId, output));

    private async Task FanOutAsync(Func<IRunNotifier, Task> call)
    {
        var errors = new List<Exception>();
        foreach (var notifier in _notifiers)
        {
            try
            {
                await call(notifier);
            }
            catch (Exception ex)
            {
                errors.Add(ex);
            }
        }
        // Reported once every notifier has been tried, so the scheduler can log it.
        if (errors.Count > 0) throw new AggregateException("One or more notifiers failed.", errors);
    }
}
