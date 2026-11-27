using CFactory.Core;

namespace CFactory.Core.Tests;

public class CommitStepLinesTests
{
    private static async Task<(InMemoryRunStore Store, RunContext Context, List<string> Lines)> SetUpAsync()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("body"), "r", @"C:\repos\r");
        await store.AddTasksAsync(run.Id, 1, [new TaskDraft("T", "d", ["AC1"], [])]);
        var context = new RunContext(run, @"C:\wt\run-7")
        {
            Workspace = new Workspace(@"C:\repos\r", @"C:\wt\run-7", "b", @"C:\repos\r\.git", "gitdir: fake"),
            TaskNumber = 1,
        };
        return (store, context, []);
    }

    [Fact]
    public async Task The_counted_lines_reach_the_task()
    {
        var (store, context, lines) = await SetUpAsync();
        var provider = new FakeWorkspaceProvider { Lines = (7, 3) };

        var result = await new CommitStep(store, provider).ExecuteAsync(context,
            (_, text) => { lines.Add(text); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(StepResult.Ok, result);
        var task = Assert.Single(await store.ListTasksAsync(context.Run.Id));
        Assert.Equal(7, task.LinesAdded);
        Assert.Equal(3, task.LinesRemoved);
    }

    [Fact]
    public async Task A_cancelled_count_still_marks_the_task_done_and_sets_the_run_commit()
    {
        var (store, context, lines) = await SetUpAsync();
        var provider = new FakeWorkspaceProvider();
        provider.Throws["count-lines"] = new OperationCanceledException();

        var result = await new CommitStep(store, provider).ExecuteAsync(context,
            (_, text) => { lines.Add(text); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(StepResult.Ok, result);
        var task = Assert.Single(await store.ListTasksAsync(context.Run.Id));
        Assert.Equal(TaskState.Done, task.State);
        Assert.Null(task.LinesAdded);
        Assert.NotNull((await store.GetRunAsync(context.Run.Id))!.CommitSha);
    }

    [Fact]
    public async Task A_failed_count_leaves_the_lines_unknown_and_writes_a_system_line()
    {
        var (store, context, lines) = await SetUpAsync();
        var provider = new FakeWorkspaceProvider();
        provider.Throws["count-lines"] = new WorkspaceException("boom");

        var result = await new CommitStep(store, provider).ExecuteAsync(context,
            (_, text) => { lines.Add(text); return Task.CompletedTask; }, CancellationToken.None);

        Assert.Equal(StepResult.Ok, result);
        var task = Assert.Single(await store.ListTasksAsync(context.Run.Id));
        Assert.Equal(TaskState.Done, task.State);
        Assert.Null(task.LinesAdded);
        Assert.Null(task.LinesRemoved);
        Assert.Contains(lines, l => l.Contains("boom"));
    }
}
