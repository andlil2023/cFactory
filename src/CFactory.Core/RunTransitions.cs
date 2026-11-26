namespace CFactory.Core;

public static class RunTransitions
{
    public static bool CanTransition(RunState from, RunState to) => (from, to) switch
    {
        (RunState.Queued, RunState.Running) => true,
        (RunState.Queued, RunState.Stopped) => true,
        (RunState.Running, RunState.Succeeded) => true,
        (RunState.Running, RunState.Failed) => true,
        (RunState.Running, RunState.Stopped) => true,
        (RunState.Running, RunState.NeedsClarification) => true,
        (RunState.Running, RunState.Paused) => true,
        (RunState.Paused, RunState.Running) => true,
        (RunState.Paused, RunState.Stopped) => true,
        _ => false,
    };
}
