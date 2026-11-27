using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Host.Tests;

public class PrSyncSchedulerTests
{
    private const string Sha = "1111111111111111111111111111111111111111";
    private static readonly DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.Zero);

    private static string Show(string status) =>
        $$"""{"status":"{{status}}","creationDate":"2026-11-20T10:00:00Z","closedDate":null,"title":"T","lastMergeSourceCommit":{"commitId":"{{Sha}}"},"targetRefName":"refs/heads/main"}""";

    private static async Task<(InMemoryRunStore Store, Run Run)> StoreWithPrAsync()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), repoPath: @"C:\repo");
        await store.SetRunPullRequestAsync(run.Id, 7, "http://pr/7");
        return (store, run);
    }

    private static (PrSyncScheduler Scheduler, FakeTimeProvider Time, PullRequestGate Gate) Create(IRunStore store, ICommandRunner commands, int minutes)
    {
        var config = new FactoryConfig { PrSyncMinutes = minutes };
        var time = new FakeTimeProvider(Now);
        var gate = new PullRequestGate();
        var sync = new PullRequestSyncService(store, commands, config, time, null, gate);
        return (new PrSyncScheduler(store, sync, gate, config, time), time, gate);
    }

    private static int ShowCalls(FakeCommandRunner commands) => commands.CommandLines.Count(l => l.StartsWith("az repos pr show"));

    [Fact]
    public void PrSyncMinutes_defaults_to_60()
    {
        Assert.Equal(60, new FactoryConfig().PrSyncMinutes);
    }

    [Fact]
    public async Task With_zero_minutes_the_loop_never_syncs()
    {
        var (store, _) = await StoreWithPrAsync();
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        var (scheduler, time, _) = Create(store, commands, 0);

        await scheduler.StartAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromDays(2));
        await Task.Delay(100);
        await scheduler.StopAsync(CancellationToken.None);

        Assert.Equal(0, ShowCalls(commands));
    }

    [Fact]
    public async Task With_minutes_the_loop_syncs_only_after_the_interval()
    {
        var (store, run) = await StoreWithPrAsync();
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        var (scheduler, time, _) = Create(store, commands, 5);

        await scheduler.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(100);
        Assert.Equal(0, ShowCalls(commands));

        time.Advance(TimeSpan.FromMinutes(1));
        var outcome = await Poll.UntilAsync(() => store.GetPrOutcomeAsync(run.Id), o => o is not null);
        await scheduler.StopAsync(CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.Equal(1, ShowCalls(commands));
    }

    [Fact]
    public async Task A_paused_run_stops_the_tick()
    {
        var (store, _) = await StoreWithPrAsync();
        var paused = await store.AddRunAsync("text", "P", PbiSnapshot.Create("b"));
        await store.SetRunStateAsync(paused.Id, RunState.Running);
        await store.PauseRunAsync(paused.Id, Now.AddHours(1));
        var commands = new FakeCommandRunner();
        var (scheduler, _, _) = Create(store, commands, 5);

        Assert.Equal(0, await scheduler.TickAsync());

        Assert.Empty(commands.Requests);
    }

    [Fact]
    public async Task A_held_gate_stops_the_tick_and_the_next_tick_syncs()
    {
        var (store, _) = await StoreWithPrAsync();
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        var (scheduler, _, gate) = Create(store, commands, 5);

        using (await gate.EnterAsync())
            Assert.Equal(0, await scheduler.TickAsync());
        Assert.Empty(commands.Requests);

        Assert.Equal(1, await scheduler.TickAsync());
        Assert.Equal(1, ShowCalls(commands));
    }

    [Fact]
    public async Task A_queued_run_starts_while_a_sync_is_blocked_in_az()
    {
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Hold());
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), repoPath: @"C:\repo");
        await factory.Store.SetRunPullRequestAsync(run.Id, 7, "http://pr/7");
        var sync = factory.App.Services.GetRequiredService<PullRequestSyncService>();
        using var cts = new CancellationTokenSource();
        var blocked = sync.SyncRunAsync(run.Id, cts.Token);
        await commands.WaitForCallAsync(0);

        var response = await factory.Http.PostAsJsonAsync("/api/runs", new SubmitRequest("text", "Another", "Another body. AC: ok."));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<RunDto>())!;
        var state = await Poll.UntilAsync(async () => (await factory.Store.GetRunAsync(created.Id))!.State, s => s != RunState.Queued);

        Assert.NotEqual(RunState.Queued, state);
        Assert.False(blocked.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
    }
}
