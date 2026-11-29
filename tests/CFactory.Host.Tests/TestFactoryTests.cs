using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

public class TestFactoryTests
{
    [Fact]
    public async Task Live_fixture_holds_scheduler_snapshots_until_seed_is_complete_then_executes_real_submission()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        Run seeded;
        using (await factory.BeginSeedAsync())
        {
            seeded = await factory.Store.AddRunAsync("text", "Historical", PbiSnapshot.Create("body"));
            factory.App.Services.GetRequiredService<RunScheduler>().Wake();
            await factory.SeedReadBlocked.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(RunState.Queued, (await factory.Store.GetRunAsync(seeded.Id))!.State);
            Assert.Equal(0, runner.ExecutionCount);
            Assert.Empty(await factory.Store.ListExecutionsAsync(seeded.Id));
            await factory.Store.SetRunStateAsync(seeded.Id, RunState.Running);
            await factory.Store.SetRunStateAsync(seeded.Id, RunState.Succeeded);
        }

        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", "Real work", "Do it"));
        response.EnsureSuccessStatusCode();
        await runner.Started.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, runner.ExecutionCount);
        Assert.Equal(RunState.Succeeded, (await factory.Store.GetRunAsync(seeded.Id))!.State);
        Assert.Empty(await factory.Store.ListExecutionsAsync(seeded.Id));
    }

    [Fact]
    public async Task Inspection_fixture_can_suspend_queued_setup_without_execution()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner, inspectionOnly: true);
        var inserted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task SeedAsync()
        {
            var run = await factory.Store.AddRunAsync("text", "Fixture", PbiSnapshot.Create("body"));
            inserted.SetResult(run.Id);
            await finish.Task;
            await factory.Store.AddTasksAsync(run.Id, 1, [new TaskDraft("Task", "Do it", [], [])]);
        }
        var setup = SeedAsync();
        try
        {
            var id = await inserted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            factory.App.Services.GetRequiredService<RunScheduler>().Wake();
            var detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!;
            Assert.Equal("Queued", detail.Run.State);
            Assert.Empty(detail.Executions);
            Assert.Equal(0, runner.ExecutionCount);
            finish.SetResult();
            await setup;
            detail = (await factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{id}"))!;
            Assert.Equal("Queued", detail.Run.State);
            Assert.Single(detail.Tasks!);
            Assert.Empty(detail.Executions);
            Assert.Equal(0, runner.ExecutionCount);
        }
        finally
        {
            finish.TrySetResult();
            await setup;
        }
    }

    [Fact]
    public async Task Default_fixture_runs_the_real_scheduler_and_shutdown_persists_stopped()
    {
        var runner = new FakeAgentRunner { Hold = true };
        await using var factory = await TestFactory.StartAsync(runner);
        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", "Live", "Do it"));
        response.EnsureSuccessStatusCode();
        var run = (await response.Content.ReadFromJsonAsync<RunDto>())!;
        await runner.Started.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(1, runner.ExecutionCount);
        await factory.App.StopAsync();
        Assert.Equal(RunState.Stopped, (await factory.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(ExecutionState.Stopped, Assert.Single(await factory.Store.ListExecutionsAsync(run.Id)).State);
    }
}
