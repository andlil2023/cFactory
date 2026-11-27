using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;

namespace CFactory.Host.Tests;

public class BlockedRunTests
{
    private static readonly Dictionary<string, RepoConfig> Repos = new() { ["cfactory"] = new RepoConfig { Path = @"C:\repos\cfactory" } };

    private static readonly TaskDraft BlockedDraft = new("Use the new API", "call it", ["c1"], ["src"], null, "serverAPI", "Not published yet");

    /// <summary>A Blocked repository run with one Blocked task; its worktree folder exists.</summary>
    internal static async Task<Run> SeedBlockedRunAsync(TestFactory factory, bool worktreeExists = true)
    {
        // The live scheduler starts no queued run while a run is Paused, and its startup pass has finished. A factory
        // started with quietScheduler keeps such a Paused run for its whole life, so the seeded run is never picked up.
        if (!factory.QuietScheduler)
            throw new InvalidOperationException("Start the TestFactory with quietScheduler: true before seeding a blocked run.");
        var run = await factory.Store.AddRunAsync("text", "Blocked one", PbiSnapshot.Create("body"), "cfactory", Repos["cfactory"].Path);
        var worktree = Path.Combine(factory.Directory, $"wt-{run.Id}");
        if (worktreeExists) Directory.CreateDirectory(worktree);
        await factory.Store.SetRunWorkspaceAsync(run.Id, $"cfactory/run-{run.Id}", worktree);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
        await factory.Store.AddTasksAsync(run.Id, 1, [BlockedDraft]);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Blocked);
        return run;
    }

    private static async Task<RunDetailDto> DetailAsync(TestFactory factory, long id) =>
        (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!;

    [Fact]
    public async Task Detail_and_status_json_show_the_blocked_dependencies()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos, quietScheduler: true);
        var run = await SeedBlockedRunAsync(factory);

        var detail = await DetailAsync(factory, run.Id);

        Assert.Equal("Blocked", detail.Run.State);
        Assert.Equal(["serverAPI"], detail.Run.BlockedOn);
        var task = Assert.Single(detail.Tasks!);
        Assert.Equal(("Blocked", "serverAPI", "Not published yet"), (task.State, task.BlockedOn, task.BlockedReason));
        Assert.Empty(detail.Unblocks);
    }

    [Fact]
    public async Task Unblock_with_and_without_a_note_is_listed_in_the_detail()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos, quietScheduler: true);
        var first = await SeedBlockedRunAsync(factory);
        var withNote = await factory.Http.PostAsJsonAsync($"/api/runs/{first.Id}/unblock", new UnblockRequest("serverAPI 1.2.3 is out"));
        Assert.Equal(HttpStatusCode.OK, withNote.StatusCode);
        Assert.Equal(first.Id, (await withNote.Content.ReadFromJsonAsync<RunDto>())!.Id);

        var second = await SeedBlockedRunAsync(factory);
        var without = await factory.Http.PostAsync($"/api/runs/{second.Id}/unblock", null);
        Assert.Equal(HttpStatusCode.OK, without.StatusCode);

        var one = Assert.Single((await DetailAsync(factory, first.Id)).Unblocks);
        Assert.Equal("serverAPI 1.2.3 is out", one.Note);
        Assert.NotEqual(default, one.At);
        var two = Assert.Single((await DetailAsync(factory, second.Id)).Unblocks);
        Assert.Null(two.Note);
        Assert.NotEqual(default, two.At);
        var task = Assert.Single(await factory.Store.ListTasksAsync(first.Id));
        Assert.Contains("Developer's note on unblock: serverAPI 1.2.3 is out", task.Description);
    }

    [Fact]
    public async Task Unblock_gives_404_for_an_unknown_run_and_409_when_refused()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, quietScheduler: true);
        var unknown = await factory.Http.PostAsJsonAsync("/api/runs/999/unblock", new UnblockRequest());
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var done = await ApiTests.SeedSucceededRepoRunAsync(factory);
        var refused = await factory.Http.PostAsJsonAsync($"/api/runs/{done.Id}/unblock", new UnblockRequest());
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains($"Run #{done.Id} is Succeeded. Only a blocked run can be unblocked.", await refused.Content.ReadAsStringAsync());

        var noWorktree = await SeedBlockedRunAsync(factory, worktreeExists: false);
        var missing = await factory.Http.PostAsJsonAsync($"/api/runs/{noWorktree.Id}/unblock", new UnblockRequest());
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Contains("worktree", await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Stop_works_on_a_blocked_run_and_keeps_its_tasks_blocked()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, quietScheduler: true);
        var run = await SeedBlockedRunAsync(factory);

        var response = await factory.Http.PostAsync($"/api/runs/{run.Id}/stop", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RunState.Stopped, (await factory.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(TaskState.Blocked, Assert.Single(await factory.Store.ListTasksAsync(run.Id)).State);
    }

    [Fact]
    public async Task Clean_pull_request_and_retry_are_refused_for_a_blocked_run()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: Repos, quietScheduler: true);
        var run = await SeedBlockedRunAsync(factory);

        var clean = await factory.Http.PostAsync($"/api/runs/{run.Id}/clean", null);
        Assert.Equal(HttpStatusCode.Conflict, clean.StatusCode);
        Assert.Contains("is blocked", await clean.Content.ReadAsStringAsync());
        Assert.Empty(factory.Workspaces.Removed);
        Assert.NotNull((await factory.Store.GetRunAsync(run.Id))!.WorktreePath);

        var pr = await factory.Http.PostAsync($"/api/runs/{run.Id}/pull-request", null);
        Assert.Equal(HttpStatusCode.Conflict, pr.StatusCode);
        Assert.Contains("is blocked", await pr.Content.ReadAsStringAsync());

        var retry = await factory.Http.PostAsJsonAsync($"/api/runs/{run.Id}/retry", new RetryRequest());
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Contains("Only a failed or stopped run can be retried.", await retry.Content.ReadAsStringAsync());
        Assert.Equal(RunState.Blocked, (await factory.Store.GetRunAsync(run.Id))!.State);
    }

    [Fact]
    public async Task Client_posts_the_note_to_the_unblock_endpoint_and_maps_not_found()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner { Hold = true }, repos: Repos, quietScheduler: true);
        var run = await SeedBlockedRunAsync(factory);
        using var client = new FactoryClient(factory.Config.ApiPort);

        Assert.Null(await client.UnblockRunAsync(999, null));
        var dto = await client.UnblockRunAsync(run.Id, "go");

        Assert.Equal(run.Id, dto!.Id);
        Assert.Equal("go", Assert.Single(await factory.Store.ListUnblocksAsync(run.Id)).Note);
    }

    [Fact]
    public void Mapper_lists_distinct_blocked_names_on_the_run()
    {
        var mapper = new DtoMapper();
        var run = new Run(1, "text", "T", PbiSnapshot.Create("b"), RunState.Blocked, null, DateTimeOffset.UnixEpoch, null, null);
        PlanTask Task(int n, TaskState s, string? on) => new(n, 1, "t", "d", [], [], s, BlockedOn: on, BlockedReason: on is null ? null : "why");

        var dto = mapper.ToDto(run, [], [Task(1, TaskState.Done, null), Task(2, TaskState.Blocked, "serverAPI"), Task(3, TaskState.Blocked, "ServerApi"), Task(4, TaskState.Blocked, "other")]);

        Assert.Equal(["serverAPI", "other"], dto.BlockedOn);
        Assert.Empty(mapper.ToDto(run, [], [Task(1, TaskState.Done, null)]).BlockedOn);
        var taskDto = mapper.ToDto(Task(2, TaskState.Blocked, "serverAPI"), []);
        Assert.Equal(("serverAPI", "why"), (taskDto.BlockedOn, taskDto.BlockedReason));
    }

    [Fact]
    public void Status_lists_a_blocked_run_as_active_with_its_dependencies()
    {
        var run = new RunDto(5, "text", "Job", "Blocked", null, "sha", DateTimeOffset.UnixEpoch, null, null, null, 0, 0)
        {
            BlockedOn = ["serverAPI", "other"],
        };
        var writer = new StringWriter();

        StatusFormatter.Write(writer, [run], DateTimeOffset.UnixEpoch);

        var text = writer.ToString();
        Assert.Contains("Blocked on serverAPI, other", text);
        Assert.True(text.IndexOf("Active", StringComparison.Ordinal) < text.IndexOf("Blocked on", StringComparison.Ordinal));
        Assert.True(text.IndexOf("Blocked on", StringComparison.Ordinal) < text.IndexOf("Finished", StringComparison.Ordinal));
    }
}
