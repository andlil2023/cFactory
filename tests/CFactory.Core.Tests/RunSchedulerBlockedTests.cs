using System.Text.Json;
using CFactory.Core;

namespace CFactory.Core.Tests;

/// <summary>A run parks Blocked when its next task waits for an external dependency of the repository.</summary>
public partial class RunSchedulerTests
{
    private static List<ExternalDependency> ServerApiDependency =>
        [new ExternalDependency { Name = "serverAPI", Description = "The serverAPI NuGet package" }];

    /// <summary>A clear investigation with criteria AC1 to AC3 and tasks as (title, criterion, dependency it waits for or null).</summary>
    private static AgentResult BlockingPlan(params (string Title, string Criterion, string? On)[] tasks) => new(true, null, 5, 3,
        """{"summary":"S","criteria":[""" +
        string.Join(",", tasks.Select(t => t.Criterion).Distinct().Select(id =>
            $$"""{"id":"{{id}}","text":"Criterion {{id}}.","check":"review"}""")) +
        """],"gaps":[],"tasks":[""" +
        string.Join(",", tasks.Select(t =>
        {
            var item = new Dictionary<string, object>
            {
                ["title"] = t.Title, ["description"] = $"Do {t.Title}.", ["criteria"] = new[] { t.Criterion },
            };
            if (t.On is not null)
            {
                item["blockedOn"] = t.On;
                item["blockedReason"] = "Not published yet";
            }
            return JsonSerializer.Serialize(item);
        })) +
        "]}");

    private static async Task<List<string>> LogOf(Harness h, long runId, string stage)
    {
        var execution = Assert.Single(await h.Store.ListExecutionsAsync(runId), e => e.Stage == stage);
        return [.. (await OutputOf(h.Store, execution)).Select(o => o.Text)];
    }

    private static async Task<Run> SeedBlockedRunAsync(Harness h, RunState state = RunState.Blocked)
    {
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", RetryWorktree);
        await h.Store.AddSpecificationAsync(run.Id, new Specification(0, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)], [], []));
        await h.Store.AddTasksAsync(run.Id, 1,
        [
            new TaskDraft("Task 1", "Do it.", ["AC1"], []),
            new TaskDraft("Task 2", "Use API.", ["AC1"], [], BlockedOn: "serverAPI", BlockedReason: "Not published yet"),
        ]);
        await h.Store.SetTaskDoneAsync(run.Id, 1, FirstSha, ["a.cs"]);
        return await h.Store.SetRunStateAsync(run.Id, state);
    }

    [Fact]
    public async Task A_run_parks_Blocked_when_its_next_task_is_blocked()
    {
        await using var h = new Harness(dependencies: ServerApiDependency);
        Answer(h, BlockingPlan(("First", "AC1", null), ("Second", "AC2", null), ("Third", "AC3", "serverAPI")), (_, index, _) =>
        {
            h.Workspaces.CommitSha = new string((char)('1' + index), 40);
            return Task.FromResult(Ok);
        });

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Blocked);

        Assert.Equal(2, RequestsOf(h, "implement").Count);
        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Blocked, stored.State);
        Assert.Null(stored.FailureReason);
        Assert.Null(stored.FinishedAt);
        Assert.NotNull(stored.Branch);
        Assert.NotNull(stored.WorktreePath);
        Assert.Equal(new string('2', 40), stored.CommitSha);
        Assert.Equal([TaskState.Done, TaskState.Done, TaskState.Blocked], await States(h, run.Id));
        Assert.Empty(h.Workspaces.Removed);

        var stages = (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage).ToList();
        Assert.Equal("blocked", stages[^1]);
        Assert.DoesNotContain("review", stages);
        Assert.All(await h.Store.ListExecutionsAsync(run.Id), e => Assert.NotEqual(ExecutionState.Running, e.State));
    }

    [Fact]
    public async Task A_plan_where_every_task_is_blocked_parks_right_after_investigation()
    {
        await using var h = new Harness(dependencies: ServerApiDependency);
        Answer(h, BlockingPlan(("Only", "AC1", "serverAPI")));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Blocked);

        Assert.Empty(RequestsOf(h, "implement"));
        Assert.Equal([TaskState.Blocked], await States(h, run.Id));
        Assert.DoesNotContain("implement", (await h.Store.ListExecutionsAsync(run.Id)).Select(e => e.Stage));
    }

    [Fact]
    public async Task The_run_log_says_what_the_run_waits_for()
    {
        await using var h = new Harness(dependencies: ServerApiDependency);
        Answer(h, BlockingPlan(("First", "AC1", null), ("Second", "AC2", "serverAPI"), ("Third", "AC3", "serverAPI")));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Blocked);

        Assert.Contains("blocked: 2 task(s) wait for serverAPI", await LogOf(h, run.Id, "blocked"));
    }

    [Fact]
    public async Task A_blocked_run_frees_its_slot_for_the_next_run()
    {
        await using var h = new Harness(maxActiveRuns: 1, dependencies: ServerApiDependency);
        Answer(h, BlockingPlan(("First", "AC1", null), ("Second", "AC2", "serverAPI")));

        var first = await h.SubmitRepoRunAsync();
        var second = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(first.Id, RunState.Blocked);
        await h.Notifier.WaitForRunStateAsync(second.Id, RunState.Blocked);

        Assert.Contains(RunState.Running, h.Notifier.StatesOf(second.Id));
        Assert.Equal(RunState.Blocked, (await h.Store.GetRunAsync(first.Id))!.State);
    }

    [Fact]
    public async Task A_re_plan_keeps_the_blocked_task_blocked()
    {
        await using var h = new Harness(verify: BuildAndTest, maxReplans: 1, dependencies: ServerApiDependency);
        AnswerReplan(h, BlockingPlan(("First", "AC1", null), ("Second", "AC2", null), ("Third", "AC3", "serverAPI")),
            Replanned("""{"solvable":true,"reason":"Split.","tasks":[{"title":"Split A","description":"A.","criteria":["AC2"]},{"title":"Third","description":"Do Third.","criteria":["AC3"],"blockedOn":"serverAPI","blockedReason":"Not published yet"}]}"""));
        FailTaskTwo(h);

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Blocked);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Failed, TaskState.Replaced, TaskState.Done, TaskState.Blocked], tasks.Select(t => t.State));
        Assert.Equal("serverAPI", tasks[^1].BlockedOn);
        Assert.Equal(RunState.Blocked, (await h.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task A_restart_leaves_a_Blocked_run_and_its_tasks_blocked()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedBlockedRunAsync(h);

        h.Runner.Script(Ok);
        h.AttachLoop(h.Scheduler.RunLoopAsync(h.LoopToken));
        var wake = await h.Scheduler.SubmitAsync("text", "wake", "body");
        await h.Notifier.WaitForRunStateAsync(wake.Id, RunState.Succeeded);

        var stored = (await h.Store.GetRunAsync(run.Id))!;
        Assert.Equal(RunState.Blocked, stored.State);
        Assert.Equal([TaskState.Done, TaskState.Blocked], await States(h, run.Id));
        Assert.Empty(await h.Store.ListExecutionsAsync(run.Id));
    }

    [Fact]
    public async Task Stop_stops_a_Blocked_run_and_leaves_its_tasks_blocked()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedBlockedRunAsync(h);

        Assert.True(await h.Scheduler.StopAsync(run.Id));

        Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal([TaskState.Done, TaskState.Blocked], await States(h, run.Id));
        Assert.Contains(h.Notifier.StatesOf(run.Id), s => s == RunState.Stopped);
    }

    [Fact]
    public async Task Retry_refuses_a_Blocked_run()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedBlockedRunAsync(h);

        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null));

        Assert.Equal($"Run #{run.Id} is Blocked. Only a failed or stopped run can be retried.", ex.Message);
    }

    [Fact]
    public async Task Retry_of_a_stopped_run_keeps_its_blocked_task_blocked_and_last()
    {
        await using var h = new Harness(startLoop: false);
        var run = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(run.Id, RunState.Running);
        await h.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", RetryWorktree);
        await h.Store.AddTasksAsync(run.Id, 1,
        [
            new TaskDraft("Task 1", "Do it.", ["AC1"], []),
            new TaskDraft("Task 2", "Use API.", ["AC1"], [], BlockedOn: "serverAPI", BlockedReason: "Not published yet"),
        ]);
        await h.Store.SetTaskStateAsync(run.Id, 1, TaskState.Failed);
        await h.Store.SetRunStateAsync(run.Id, RunState.Stopped);

        await h.Scheduler.RetryAsync(run.Id, null);

        var current = TaskPlan.Current(await h.Store.ListTasksAsync(run.Id));
        Assert.Equal([TaskState.Pending, TaskState.Blocked], current.Select(t => t.State));
        var blocked = current[1];
        Assert.Equal("serverAPI", blocked.BlockedOn);
        Assert.Equal("Not published yet", blocked.BlockedReason);
        Assert.Equal("Use API.", blocked.Description);
        Assert.DoesNotContain("An earlier try", blocked.Description);
    }

    [Fact]
    public async Task Retry_of_a_stopped_run_with_only_blocked_tasks_left_changes_no_task()
    {
        await using var h = new Harness(startLoop: false);
        var run = await SeedBlockedRunAsync(h);
        await h.Store.SetRunStateAsync(run.Id, RunState.Stopped);

        await h.Scheduler.RetryAsync(run.Id, null);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal([TaskState.Done, TaskState.Blocked], tasks.Select(t => t.State));
        Assert.Equal("serverAPI", tasks[1].BlockedOn);
        Assert.Equal("Use API.", tasks[1].Description);
    }

    [Fact]
    public async Task Proceed_copies_the_blocked_fields_of_the_tasks()
    {
        await using var h = new Harness(startLoop: false);
        var original = await h.Store.AddRunAsync("pbi:42", "title", PbiSnapshot.Create("the PBI body"), "r", h.RepoPath);
        await h.Store.SetRunStateAsync(original.Id, RunState.Running);
        await h.Store.SetRunStateAsync(original.Id, RunState.NeedsClarification);
        await h.Store.AddSpecificationAsync(original.Id, new Specification(1, SpecificationOutcome.NeedsClarification, "S",
            [new Criterion("AC1", "Logout works.", null, CriterionCheck.Review, null)],
            [new Gap(GapSeverity.Blocking, "AC1", "Which button?", null)], []));
        await h.Store.AddTasksAsync(original.Id, 1,
            [new TaskDraft("Use API", "D", ["AC1"], [], BlockedOn: "serverAPI", BlockedReason: "Not published yet")]);

        var proceeded = (await h.Scheduler.ProceedAsync(original.Id))!;

        var task = Assert.Single(await h.Store.ListTasksAsync(proceeded.Id));
        Assert.Equal(TaskState.Blocked, task.State);
        Assert.Equal(("serverAPI", "Not published yet"), (task.BlockedOn, task.BlockedReason));
    }

    [Fact]
    public async Task A_failed_log_write_when_parking_fails_the_run_and_the_blocked_execution()
    {
        FlakyRunStore flaky = null!;
        await using var h = new Harness(wrapStore: inner => flaky = new FlakyRunStore(inner), dependencies: ServerApiDependency);
        flaky.FailAppendForStage = "blocked";
        Answer(h, BlockingPlan(("First", "AC1", null), ("Second", "AC2", "serverAPI")));

        var run = await h.SubmitRepoRunAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);

        var execution = Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "blocked");
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Equal("cannot append output", execution.Error);
        Assert.Contains("cannot append output", (await h.Store.GetRunAsync(run.Id))!.FailureReason);
    }
}
