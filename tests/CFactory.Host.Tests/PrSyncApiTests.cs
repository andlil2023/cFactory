using System.Net;
using System.Net.Http.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace CFactory.Host.Tests;

// These fixtures emit scripted successful output on stdout only.
internal sealed class StdoutCommandRunner(FakeCommandRunner inner) : ISeparatedCommandRunner
{
    public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
        inner.RunAsync(request, onLine, ct);

    public Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onStdout, Func<string, Task> onStderr, CancellationToken ct) =>
        inner.RunAsync(request, onStdout, ct);
}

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

    private sealed class TimerRegistrationTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly TaskCompletionSource registered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Registered => registered.Task;
        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            registered.TrySetResult();
            return timer;
        }
    }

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
        var time = new FakeTimeProvider(Now);
        var observedTime = new TimerRegistrationTimeProvider(time);
        var config = new FactoryConfig { PrSyncMinutes = 5 };
        var gate = new PullRequestGate();
        var sync = new PullRequestSyncService(store, commands, config, observedTime, null, gate);
        var scheduler = new PrSyncScheduler(store, sync, gate, config, observedTime);

        await scheduler.StartAsync(CancellationToken.None);
        await observedTime.Registered.WaitAsync(TimeSpan.FromSeconds(15));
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
    public async Task Tick_skips_invalid_and_final_runs_then_syncs_eligible_runs_in_order()
    {
        var store = new InMemoryRunStore();
        async Task<Run> Add(long pr, string provider, string? repository = null)
        {
            var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), repoPath: @"C:\repo", hostingProvider: provider, githubRepository: repository);
            await store.SetRunPullRequestAsync(run.Id, pr, "http://pr/" + pr);
            return run;
        }
        var unknown = await Add(1, "other");
        var missing = await Add(2, GitHosting.GitHub);
        var invalid = await Add(3, GitHosting.GitHub, "enterprise.example/a/b");
        var final = await Add(4, GitHosting.GitHub, "owner/repo");
        var saved = new PrOutcome(final.Id, "abandoned", Now.AddDays(-2), Now.AddDays(-1), null, null, null, null, null, true, Now.AddHours(-1));
        await store.UpsertPrOutcomeAsync(saved);
        var azure = await Add(5, GitHosting.AzureDevOps);
        var github = await Add(6, GitHosting.GitHub, "owner/repo");
        var commands = new FakeCommandRunner()
            .On("az repos pr show --id 5 --output json", FakeCommand.Pass(Show("active")))
            .On("gh pr view 6 --repo github.com/owner/repo --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title",
                FakeCommand.Pass("{\"state\":\"OPEN\",\"createdAt\":\"2026-11-20T10:00:00Z\"}"));
        var (scheduler, _, _) = Create(store, new StdoutCommandRunner(commands), 5);
        Assert.Equal(2, await scheduler.TickAsync());
        Assert.Equal(new[] { "az repos pr show --id 5 --output json", "gh pr view 6 --repo github.com/owner/repo --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title" }, commands.CommandLines);
        Assert.Equal(saved, await store.GetPrOutcomeAsync(final.Id));
        foreach (var run in new[] { unknown, missing, invalid }) Assert.Null(await store.GetPrOutcomeAsync(run.Id));
        Assert.Equal("active", (await store.GetPrOutcomeAsync(azure.Id))!.Status);
        Assert.Equal("active", (await store.GetPrOutcomeAsync(github.Id))!.Status);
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

    private sealed class DelayedOutcomeStore : InMemoryRunStore
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<PrOutcome?> GetPrOutcomeAsync(long runId)
        {
            Reading.TrySetResult();
            await Resume.Task;
            return await base.GetPrOutcomeAsync(runId);
        }
    }

    [Fact]
    public async Task Tick_stops_if_gate_becomes_busy_during_candidate_read()
    {
        var store = new DelayedOutcomeStore();
        var run = await store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), repoPath: @"C:\repo");
        await store.SetRunPullRequestAsync(run.Id, 7, "http://pr/7");
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        var (scheduler, _, gate) = Create(store, commands, 5);
        var timeout = TimeSpan.FromSeconds(5);
        var tick = scheduler.TickAsync();
        await store.Reading.Task.WaitAsync(timeout);
        using (await gate.EnterAsync())
        {
            store.Resume.SetResult();
            Assert.Equal(0, await tick.WaitAsync(timeout));
            Assert.Empty(commands.Requests);
        }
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

public class PrSyncEndpointTests
{
    private const string Sha = "1111111111111111111111111111111111111111";

    private static string Show(string status) =>
        $$"""{"status":"{{status}}","creationDate":"2026-11-20T10:00:00Z","closedDate":null,"title":"T","lastMergeSourceCommit":{"commitId":"{{Sha}}"},"targetRefName":"refs/heads/main"}""";

    private static async Task<Run> AddPrRunAsync(IRunStore store, long prId)
    {
        var run = await store.AddRunAsync("text", "T" + prId, PbiSnapshot.Create("b"), repoPath: @"C:\repo" + prId);
        await store.SetRunPullRequestAsync(run.Id, prId, "http://pr/" + prId);
        return run;
    }

    private static async Task<(int Exit, string Out, string Err)> CliAsync(string directory, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var context = new CliContext(directory, stdout, stderr, new FakeDashboardLauncher(),
            _ => new FakeAgentRunner(), _ => new FakeWorkspaceProvider(), TimeProvider.System)
            { CreateCommandRunner = _ => new FakeCommandRunner() };
        var exit = await Commands.RunAsync(args, context);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    [Fact]
    public async Task Unknown_run_gives_404_and_run_without_pr_gives_409()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var plain = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));

        var missing = await factory.Http.PostAsync("/api/runs/999/pr-sync", null);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("Run #999 not found.", await missing.Content.ReadAsStringAsync());
        var conflict = await factory.Http.PostAsync($"/api/runs/{plain.Id}/pr-sync", null);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task One_run_sync_stores_and_returns_the_outcome()
    {
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var run = await AddPrRunAsync(factory.Store, 7);

        var response = await factory.Http.PostAsync($"/api/runs/{run.Id}/pr-sync", null);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<PrSyncResultDto>())!;

        Assert.Equal("active", Assert.Single(result.Synced).Status);
        Assert.Empty(result.Failures);
        Assert.Equal("active", (await factory.Store.GetPrOutcomeAsync(run.Id))!.Status);
    }

    [Fact]
    public async Task Sync_all_returns_synced_and_failures_and_stores_nothing_for_the_failed()
    {
        var commands = new FakeCommandRunner()
            .On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")))
            .On("az repos pr show --id 8 --output json", FakeCommand.Fail(1, "boom"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var good = await AddPrRunAsync(factory.Store, 7);
        var bad = await AddPrRunAsync(factory.Store, 8);

        var response = await factory.Http.PostAsync("/api/pr-sync", null);
        var result = (await response.Content.ReadFromJsonAsync<PrSyncResultDto>())!;

        Assert.Equal(good.Id, Assert.Single(result.Synced).RunId);
        Assert.Equal(bad.Id, Assert.Single(result.Failures).RunId);
        Assert.Null(await factory.Store.GetPrOutcomeAsync(bad.Id));
    }

    [Fact]
    public async Task Cli_prints_the_summary_and_exits_0_when_all_sync()
    {
        var commands = new FakeCommandRunner().On("az repos pr show --id 7 --output json", FakeCommand.Pass(Show("active")));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var run = await AddPrRunAsync(factory.Store, 7);

        var all = await CliAsync(factory.Directory, "pr-sync");
        Assert.Equal(0, all.Exit);
        Assert.Contains($"Run #{run.Id}: pull request active", all.Out);
        Assert.Contains("Synced 1 pull request(s), 0 failed.", all.Out);

        var one = await CliAsync(factory.Directory, "pr-sync", run.Id.ToString());
        Assert.Equal(0, one.Exit);
    }

    [Fact]
    public async Task Cli_exits_1_and_prints_failures_to_stderr()
    {
        var commands = new FakeCommandRunner().On("az repos pr show --id 8 --output json", FakeCommand.Fail(1, "boom"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: commands);
        var bad = await AddPrRunAsync(factory.Store, 8);

        var result = await CliAsync(factory.Directory, "pr-sync");

        Assert.Equal(1, result.Exit);
        Assert.Contains("Synced 0 pull request(s), 1 failed.", result.Out);
        Assert.Contains($"Run #{bad.Id}:", result.Err);
        Assert.Contains("boom", result.Err);
    }

    [Fact]
    public async Task Cli_syncs_github_and_skips_ineligible_and_no_pr_runs()
    {
        var commands = new FakeCommandRunner().On(
            "gh pr view 7 --repo github.com/owner/repo --json state,createdAt,closedAt,mergedAt,headRefOid,baseRefName,title",
            FakeCommand.Pass("{\"state\":\"OPEN\",\"createdAt\":\"2026-11-20T10:00:00Z\"}"));
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), commands: new StdoutCommandRunner(commands), startScheduler: false);
        async Task<Run> Add(string provider, string? repository, long? pr)
        {
            var run = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"), repoPath: @"C:\repo", hostingProvider: provider, githubRepository: repository);
            if (pr is not null) await factory.Store.SetRunPullRequestAsync(run.Id, pr.Value, "http://pr/" + pr);
            return run;
        }
        var plain = await Add(GitHosting.GitHub, "owner/repo", null);
        var unknown = await Add("other", null, 1);
        var missing = await Add(GitHosting.GitHub, null, 2);
        var invalid = await Add(GitHosting.GitHub, "enterprise.example/a/b", 3);
        var good = await Add(GitHosting.GitHub, "owner/repo", 7);

        var all = await CliAsync(factory.Directory, "pr-sync");
        Assert.Equal(0, all.Exit);
        Assert.Contains("Synced 1 pull request(s), 0 failed.", all.Out);
        Assert.Contains($"Run #{good.Id}: pull request active", all.Out);
        Assert.Null(await factory.Store.GetPrOutcomeAsync(plain.Id));
        var one = await CliAsync(factory.Directory, "pr-sync", good.Id.ToString());
        Assert.Equal(0, one.Exit);
        Assert.Contains($"Run #{good.Id}: pull request active", one.Out);
        var refusal = await CliAsync(factory.Directory, "pr-sync", unknown.Id.ToString());
        Assert.Equal(1, refusal.Exit);
        Assert.Contains("other", refusal.Err);
        foreach (var run in new[] { missing, invalid })
        {
            refusal = await CliAsync(factory.Directory, "pr-sync", run.Id.ToString());
            Assert.Equal(1, refusal.Exit);
            Assert.Contains("GitHubRepository", refusal.Err);
        }
        Assert.Equal(2, commands.CommandLines.Count);
        Assert.All(commands.CommandLines, line => Assert.StartsWith("gh pr view 7 ", line));
    }

    [Fact]
    public async Task Cli_exits_1_for_an_unknown_run_and_a_run_without_pr()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner());
        var plain = await factory.Store.AddRunAsync("text", "T", PbiSnapshot.Create("b"));

        var unknown = await CliAsync(factory.Directory, "pr-sync", "99");
        Assert.Equal((1, "Run #99 not found."), (unknown.Exit, unknown.Err.TrimEnd()));
        var none = await CliAsync(factory.Directory, "pr-sync", plain.Id.ToString());
        Assert.Equal(1, none.Exit);
        Assert.Contains("no pull request", none.Err);
    }
}
