using CFactory.Core;

namespace CFactory.Host.Tests;

public class DtoMapperTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Run NewRun() =>
        new(7, "text", "title", PbiSnapshot.Create("text"), RunState.Running, null, T0, T0, null);

    private static AgentExecution Exec(long id, ExecutionState state) =>
        new(id, 7, "implement", "implement", "sonnet", state, T0, state == ExecutionState.Running ? null : T0, 0, 0, null);

    [Fact]
    public void The_run_carries_how_many_executions_it_has_and_how_many_ended()
    {
        var mapper = new DtoMapper();

        var none = mapper.ToDto(NewRun(), []);
        var started = mapper.ToDto(NewRun(), [Exec(1, ExecutionState.Succeeded), Exec(2, ExecutionState.Failed), Exec(3, ExecutionState.Running)]);

        Assert.Equal((0, 0), (none.ExecutionCount, none.FinishedExecutionCount));
        Assert.Equal((3, 2), (started.ExecutionCount, started.FinishedExecutionCount));
    }
}
