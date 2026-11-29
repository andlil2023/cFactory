using System.Reflection;
using CFactory.Core;

namespace CFactory.Host.Tests;

// Keep the SQLite implementation (including its benchmark interface) behind a test-only
// read barrier. Only scheduler/API list snapshots wait; individual writes remain ordinary
// store operations, with all production transition validation intact.
public interface IFixtureStore : IRunStore, IBenchStore { }

public class FixtureStore : DispatchProxy
{
    private IRunStore _inner = null!;
    internal SemaphoreSlim SetupGate { get; } = new(1, 1);
    internal TaskCompletionSource ReadBlocked { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal static (IFixtureStore Store, FixtureStore Barrier) Create(IRunStore inner)
    {
        var store = DispatchProxy.Create<IFixtureStore, FixtureStore>();
        var barrier = (FixtureStore)(object)store;
        barrier._inner = inner;
        return (store, barrier);
    }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IRunStore.ListRunsAsync)) return ListRunsAsync();
        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
            throw;
        }
    }

    private async Task<IReadOnlyList<Run>> ListRunsAsync()
    {
        if (SetupGate.CurrentCount == 0) ReadBlocked.TrySetResult();
        await SetupGate.WaitAsync();
        try
        {
            var runs = await _inner.ListRunsAsync();
            // Startup recovery precedes the scheduler's first list read. Do not let
            // fixture setup race that recovery either.
            Ready.TrySetResult();
            return runs;
        }
        finally { SetupGate.Release(); }
    }
}
