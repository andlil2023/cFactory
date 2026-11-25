namespace CFactory.Core;

/// <summary>
/// Runs the tasks of a run one by one, in number order: the first Pending task of the current plan is marked Running,
/// implemented with its checks and committed, until no Pending task is left. A run without stored tasks first gets the
/// one task the factory makes itself. Returns null when every task is done, or how a task ended the run.
/// A stop is the scheduler's: it stops the Running task.
/// </summary>
internal sealed class TaskLoop(IRunStore store, StepRunner steps, Func<Func<IRunNotifier, Task>, Task> notify)
{
    public async Task<StepEnd?> RunAsync(TaskLoopStep step, RunContext context, CancellationToken ct)
    {
        var runId = context.Run.Id;
        if ((await store.ListTasksAsync(runId)).Count == 0)
        {
            // A run that was not investigated, or that proceeds from a run without tasks.
            IReadOnlyList<string> criteria = [.. context.Specification?.Criteria.Select(c => c.Id) ?? []];
            await store.AddTasksAsync(runId, 1, [TaskPlan.Single(context.Run.Title, criteria)]);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var tasks = await store.ListTasksAsync(runId);
            if (TaskPlan.Current(tasks).FirstOrDefault(t => t.State == TaskState.Pending) is not { } next) return null;
            if (await RunTaskAsync(step, context, next, ct) is { } end) return end;
        }
    }

    /// <summary>Implements and commits one task: null when it is Done, else how it ended the run.</summary>
    private async Task<StepEnd?> RunTaskAsync(TaskLoopStep step, RunContext context, PlanTask task, CancellationToken ct)
    {
        var runId = context.Run.Id;
        var running = await store.SetTaskStateAsync(runId, task.Number, TaskState.Running);
        var tasks = await store.ListTasksAsync(runId);
        var replan = (await store.ListReplansAsync(runId)).LastOrDefault();
        var scope = ScopeFor(tasks, running, replan);
        context.TaskNumber = task.Number;
        context.Scope = scope;

        AgentStepEnd? implemented;
        StepEnd? committed = null;
        try
        {
            implemented = await steps.RunAgentStepAsync(step.Implement, context, ct);
            if (implemented is null) committed = await steps.RunFactoryStepAsync(step.Commit, context, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The run fails unexpectedly, and the task with it.
            await SetTaskStateAsync(store, runId, task.Number, TaskState.Failed);
            throw;
        }
        finally
        {
            context.TaskNumber = null;
            context.Scope = null;
        }

        if (implemented is null && committed is null)
        {
            await ShowRunAsync(context);
            return null;
        }

        // Stop wins over a failure recorded while the stop was landing.
        ct.ThrowIfCancellationRequested();
        await SetTaskStateAsync(store, runId, task.Number, TaskState.Failed);
        if (implemented is { Rejection: not null }) return RejectedForGood(tasks, running, scope, implemented);
        // An agent error, a review without a verdict, a tampered worktree or a failed commit is not a problem of the
        // plan: the run fails with the step's reason.
        return committed ?? StepEnd.FailedWith(implemented!.Reason);
    }

    /// <summary>
    /// How a task the checks rejected for good (attempts used up, or a final rejection) ends the run. With one task and
    /// no re-plan the reason is the step's own; otherwise it names the task by its place in the current plan.
    /// </summary>
    private static StepEnd RejectedForGood(IReadOnlyList<PlanTask> tasks, PlanTask task, TaskScope? scope, AgentStepEnd rejected)
    {
        if (scope is null) return new StepEnd(RunState.Failed, rejected.Reason);
        var label = TaskPlan.Label(tasks, task);
        var summary = rejected.Rejection!.Summary;
        return new StepEnd(RunState.Failed, rejected.Final
            ? $"{label} stopped after attempt {rejected.Attempt}: {summary}"
            : $"{label} did not succeed after {rejected.Attempt} attempts: {summary}");
    }

    /// <summary>Null when the current plan has one task and the run was never re-planned: the prompts are then unchanged.</summary>
    private static TaskScope? ScopeFor(IReadOnlyList<PlanTask> tasks, PlanTask task, Replan? replan)
    {
        var plan = TaskPlan.Current(tasks);
        if (plan.Count == 1 && replan is null) return null;
        var position = plan.Select(t => t.Number).ToList().IndexOf(task.Number) + 1;
        // The failed task is not in the current plan: its title comes from all the tasks.
        var failedTitle = replan is null ? null : tasks.FirstOrDefault(t => t.Number == replan.FailedTask)?.Title;
        return new TaskScope(task, position, plan.Count, plan, replan, failedTitle);
    }

    /// <summary>The commit step recorded the commit on the run: the dashboard sees it after every task.</summary>
    private async Task ShowRunAsync(RunContext context)
    {
        var current = await store.GetRunAsync(context.Run.Id) ?? context.Run;
        context.Run = current;
        await notify(n => n.RunChangedAsync(current));
    }

    /// <summary>A task state written on a failure path: a failed write is tried once more, like an execution row.</summary>
    private static async Task SetTaskStateAsync(IRunStore store, long runId, int number, TaskState state)
    {
        try
        {
            await store.SetTaskStateAsync(runId, number, state);
        }
        catch (Exception)
        {
            await store.SetTaskStateAsync(runId, number, state);
        }
    }

    /// <summary>
    /// After a stop: every Running task of the run becomes Stopped. Each write is tried once more on a store error; a
    /// second failure is thrown.
    /// </summary>
    public static async Task StopRunningTasksAsync(IRunStore store, long runId)
    {
        foreach (var task in (await store.ListTasksAsync(runId)).Where(t => t.State == TaskState.Running))
            await SetTaskStateAsync(store, runId, task.Number, TaskState.Stopped);
    }
}
