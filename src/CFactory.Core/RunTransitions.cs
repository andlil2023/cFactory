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
        (RunState.Running, RunState.ReviewFailed) => true,
        (RunState.ReviewFailed, RunState.Queued) => true,
        (RunState.ReviewFailed, RunState.Succeeded) => true,
        (RunState.ReviewFailed, RunState.Stopped) => true,
        (RunState.Running, RunState.Blocked) => true,
        (RunState.Blocked, RunState.Queued) => true,
        (RunState.Blocked, RunState.Stopped) => true,
        (RunState.Failed, RunState.Queued) => true,
        (RunState.Stopped, RunState.Queued) => true,
        _ => false,
    };
}
