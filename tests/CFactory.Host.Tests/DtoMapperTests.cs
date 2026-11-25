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

    private static PlanTask Task(int number, TaskState state) => new(number, 1, $"t{number}", "d", ["c"], [], state);

    [Fact]
    public void The_run_carries_the_size_of_its_current_plan_and_the_done_count()
    {
        var tasks = new[]
        {
            Task(1, TaskState.Done), Task(2, TaskState.Failed), Task(3, TaskState.Replaced),
            Task(4, TaskState.Pending), Task(5, TaskState.Pending),
        };

        var dto = new DtoMapper().ToDto(NewRun(), [], tasks);

        Assert.Equal(TaskPlan.Current(tasks).Count, dto.TaskCount);
        Assert.Equal(3, dto.TaskCount);
        Assert.Equal(1, dto.TasksDone);
    }

    [Fact]
    public void A_run_without_tasks_has_zero_counts()
    {
        var dto = new DtoMapper().ToDto(NewRun(), []);

        Assert.Equal((0, 0), (dto.TaskCount, dto.TasksDone));
    }

    [Fact]
    public void Task_attempts_are_the_highest_implement_attempt_of_the_task()
    {
        var mapper = new DtoMapper();
        AgentExecution Make(long id, string stage, int attempt, int? task) =>
            new(id, 7, stage, stage, "sonnet", ExecutionState.Succeeded, T0, T0, 0, 0, null, attempt, task);
        var executions = new[]
        {
            Make(1, "implement", 1, 1), Make(2, "implement", 3, 1), Make(3, "implement", 2, 1),
            Make(4, "review", 5, 1), Make(5, "implement", 4, 3),
        };

        var first = mapper.ToDto(Task(1, TaskState.Done), executions);
        var second = mapper.ToDto(Task(2, TaskState.Pending), executions);

        Assert.Equal(3, first.Attempts);
        Assert.Equal("Done", first.State);
        Assert.Equal(0, second.Attempts);
        Assert.Equal("Pending", second.State);
    }
}
