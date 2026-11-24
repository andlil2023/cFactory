using CFactory.Core;

namespace CFactory.Core.Tests;

public class RunTransitionsTests
{
    private static readonly HashSet<(RunState, RunState)> Allowed =
    [
        (RunState.Queued, RunState.Running),
        (RunState.Queued, RunState.Stopped),
        (RunState.Running, RunState.Succeeded),
        (RunState.Running, RunState.Failed),
        (RunState.Running, RunState.Stopped),
    ];

    public static TheoryData<RunState, RunState, bool> Cases()
    {
        var data = new TheoryData<RunState, RunState, bool>();
        foreach (var from in Enum.GetValues<RunState>())
            foreach (var to in Enum.GetValues<RunState>())
                data.Add(from, to, Allowed.Contains((from, to)));
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Transitions(RunState from, RunState to, bool expected)
    {
        Assert.Equal(expected, RunTransitions.CanTransition(from, to));
    }
}
