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
        (RunState.Running, RunState.NeedsClarification),
        (RunState.Running, RunState.Paused),
        (RunState.Paused, RunState.Running),
        (RunState.Paused, RunState.Stopped),
        (RunState.Running, RunState.ReviewFailed),
        (RunState.ReviewFailed, RunState.Queued),
        (RunState.ReviewFailed, RunState.Succeeded),
        (RunState.ReviewFailed, RunState.Stopped),
        (RunState.Running, RunState.Blocked),
        (RunState.Blocked, RunState.Queued),
        (RunState.Blocked, RunState.Stopped),
        (RunState.Failed, RunState.Queued),
        (RunState.Stopped, RunState.Queued),
    ];

    [Theory]
    [InlineData(RunState.Running)]
    [InlineData(RunState.Failed)]
    public void ReviewFailed_cannot_go_to_running_or_failed(RunState to)
    {
        Assert.False(RunTransitions.CanTransition(RunState.ReviewFailed, to));
    }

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

    [Fact]
    public void Running_can_end_as_needs_clarification()
    {
        Assert.True(RunTransitions.CanTransition(RunState.Running, RunState.NeedsClarification));
    }

    [Theory]
    [InlineData(RunState.Queued)]
    [InlineData(RunState.Running)]
    [InlineData(RunState.Succeeded)]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    [InlineData(RunState.NeedsClarification)]
    [InlineData(RunState.Paused)]
    public void Needs_clarification_is_final(RunState to)
    {
        Assert.False(RunTransitions.CanTransition(RunState.NeedsClarification, to));
    }

    [Fact]
    public void A_queued_run_cannot_jump_to_needs_clarification()
    {
        Assert.False(RunTransitions.CanTransition(RunState.Queued, RunState.NeedsClarification));
    }
}
