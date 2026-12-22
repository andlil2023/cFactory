using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using CFactory.Host;
using CFactory.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CFactory.Host.Tests;

/// <summary>The real dashboard hub and state store, hosted in-process on a loopback port.</summary>
public sealed class HubHost : IAsyncDisposable
{
    private readonly WebApplication _app;

    private HubHost(WebApplication app, int port, FactoryStateStore store)
    {
        _app = app;
        Port = port;
        Store = store;
    }

    public int Port { get; }
    public FactoryStateStore Store { get; }
    public Uri Url => new($"http://127.0.0.1:{Port}");

    /// <summary>Invokes a dashboard -> factory action on the connected factory, as the dashboard's state store does.</summary>
    public Task<RunActionResultDto> InvokeActionAsync(string method, long runId) =>
        _app.Services.GetRequiredService<IHubContext<FactoryHub>>().Clients.Client(Store.ConnectionId!)
            .InvokeAsync<RunActionResultDto>(method, runId, CancellationToken.None);

    public Task<RunActionResultDto> InvokeActionAsync(string method, long runId, object argument) =>
        _app.Services.GetRequiredService<IHubContext<FactoryHub>>().Clients.Client(Store.ConnectionId!)
            .InvokeAsync<RunActionResultDto>(method, runId, argument, CancellationToken.None);

    /// <summary>Invokes a dashboard -> factory query on the connected factory, as the dashboard's state store does.</summary>
    public Task<T> InvokeQueryAsync<T>(string method, object argument, CancellationToken cancellationToken = default) =>
        _app.Services.GetRequiredService<IHubContext<FactoryHub>>().Clients.Client(Store.ConnectionId!)
            .InvokeAsync<T>(method, argument, cancellationToken);

    public static async Task<HubHost> StartAsync(int? port = null, long? maxReceiveMessageSize = null)
    {
        var actualPort = port ?? TestPorts.Free();
        var builder = WebApplication.CreateBuilder();
        // As FactoryApp.Build does: environment variables (LoopbackTests sets some) must not widen the listener.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection();
        builder.WebHost.UseUrls($"http://127.0.0.1:{actualPort}");
        builder.Logging.ClearProviders();
        builder.Services.AddFactoryHub();
        if (maxReceiveMessageSize is long max)
            builder.Services.Configure<HubOptions<FactoryHub>>(o => o.MaximumReceiveMessageSize = max);
        var app = builder.Build();
        app.UseFactoryHubGuard();
        app.MapFactoryHub();
        await app.StartAsync();
        return new HubHost(app, actualPort, app.Services.GetRequiredService<FactoryStateStore>());
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

public class DashboardLinkTests
{
    private static readonly TimeSpan FastRetry = TimeSpan.FromMilliseconds(100);

    private static async Task<DashboardLink> StartLinkAsync(Uri url, IRunStore store)
    {
        var link = new DashboardLink(url, store, FastRetry);
        await link.StartAsync(CancellationToken.None);
        return link;
    }

    private static async Task WaitForAsync(Func<bool> condition, string what, int seconds = 15)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for: {what}");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Connect_sends_full_state()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("queued one", "text a", RunState.Queued);
        var running = runs.SeedRun("running one", "text b", RunState.Running);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            Assert.Equal(Environment.MachineName, hub.Store.MachineName);
            Assert.Equal(["queued one"], hub.Store.Queue.Select(r => r.Title));
            Assert.Equal([running.Id], hub.Store.Active.Select(r => r.Id));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task RunChanged_reaches_store()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var updated = await runs.SetRunStateAsync(run.Id, RunState.Running);
            await link.RunChangedAsync(updated);

            await WaitForAsync(() => hub.Store.Active.Any(r => r.Id == run.Id), "run active");
            Assert.Empty(hub.Store.Queue);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_run_change_carries_the_task_counts()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await runs.AddTasksAsync(run.Id, 1, [new TaskDraft("a", "d", ["c"], []), new TaskDraft("b", "d", ["c"], [])]);
        await runs.SetTaskDoneAsync(run.Id, 1, "abc", []);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var updated = await runs.SetRunStateAsync(run.Id, RunState.Running);
            await link.RunChangedAsync(updated);

            await WaitForAsync(() => hub.Store.Active.Any(r => r.Id == run.Id && r.TaskCount == 2), "task count sent");
            Assert.Equal(1, hub.Store.Active.Single(r => r.Id == run.Id).TasksDone);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ExecutionChanged_resends_owning_run_with_model()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
            await link.ExecutionChangedAsync(execution);

            await WaitForAsync(() => hub.Store.Queue.Any(r => r.Model == "opus"), "model shown");
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Output_reaches_store_in_order()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Running);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
            var log = new List<string>();
            var gate = new object();
            hub.Store.OutputAppended += (_, o) => { lock (gate) log.Add($"o{o.Seq}"); };
            hub.Store.Changed += () => { lock (gate) log.Add("c"); };

            await link.OutputAppendedAsync(run.Id, await runs.AppendOutputAsync(execution.Id, "text", "one"));
            await link.RunChangedAsync(run);
            for (var i = 0; i < 20; i++)
                await link.OutputAppendedAsync(run.Id, await runs.AppendOutputAsync(execution.Id, "text", $"line {i}"));

            await WaitForAsync(() => { lock (gate) return log.Count == 22; }, "all events");
            string[] expected = ["o1", "c", .. Enumerable.Range(2, 20).Select(i => $"o{i}")];
            lock (gate) Assert.Equal(expected, log);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Detail_request_roundtrips()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "snapshot body", RunState.Running);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        await runs.AppendOutputAsync(execution.Id, "text", "first");
        await runs.AppendOutputAsync(execution.Id, "text", "second");
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var detail = await hub.Store.GetRunDetailAsync(run.Id);

            Assert.NotNull(detail);
            Assert.Equal(run.Id, detail.Run.Id);
            Assert.Equal("snapshot body", detail.SnapshotText);
            Assert.Single(detail.Executions);
            Assert.Equal(["first", "second"], detail.Output.Select(o => o.Text));
            Assert.Null(await hub.Store.GetRunDetailAsync(999));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Linked_detail_near_receive_limit_keeps_logs_and_pages_policy_separately()
    {
        // Scale down the production limit to exercise the real hub boundary without a 64 MiB fixture.
        const int limit = 64 * 1024;
        await using var rig = await ActionRig.StartAsync(startScheduler: false, maxReceiveMessageSize: limit);
        var store = (SqliteRunStore)rig.Factory.Store;
        var run = await rig.Factory.SeedRunAsync(RunState.Failed, repo: "cfactory");
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture");
        var log = new string('x', limit - 4096);
        await store.AppendOutputAsync(execution.Id, "text", log);
        var definitions = Enumerable.Range(0, 700).Select(i =>
            new Rule($"fixture-{i:D4}", RuleKind.Coding, RuleSeverity.Must, [], [], "body")).ToArray();
        var capture = await store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(new RuleSet(definitions, [])));
        var selected = capture.Inventory[^1];
        var receipt = new RequestPolicyReceipt(execution.Id, true, RequestDispatchEvidence.IntentRecorded,
            capture.Revision, [new RequestRuleReference(selected.Position, selected.Revision)]);
        await store.SaveRequestPolicyAsync(receipt);

        var detail = await rig.Hub.Store.GetRunDetailAsync(run.Id);
        Assert.NotNull(detail);
        Assert.Equal(log, Assert.Single(detail.Output).Text);
        Assert.Null(detail.CapturedPolicy);
        Assert.Null(Assert.Single(detail.Executions).RequestPolicy);

        var first = await rig.Hub.InvokeQueryAsync<RunPolicyChunkDto>(HubContract.GetRunPolicyChunk, new RunPolicyChunkQuery(run.Id));
        Assert.False(first.IsLast);
        Assert.Equal(RunPolicyChunkDto.MaxBytes, first.Bytes.Length);
        var policy = await rig.Hub.Store.GetRunPolicyAsync(run.Id, CancellationToken.None);
        Assert.NotNull(policy);
        var inventory = Assert.IsType<CapturedPolicyDto>(policy.CapturedPolicy);
        Assert.Equal(capture.Revision, inventory.Revision);
        Assert.Equal(capture.Inventory.Select(r => new PolicyDefinitionDto(r.Position, r.Id, r.Revision)), inventory.Definitions);
        Assert.Equal(inventory.Definitions[^1], Assert.Single(policy.Executions[execution.Id].IncludedRules!));
        Assert.Equal("intent-recorded", policy.Executions[execution.Id].Dispatch);

        await store.SaveRequestPolicyAsync(receipt with { Dispatch = RequestDispatchEvidence.RunnerReturned });
        Assert.Null(await rig.Hub.InvokeQueryAsync<RunPolicyChunkDto?>(HubContract.GetRunPolicyChunk,
            new RunPolicyChunkQuery(run.Id, first.Bytes.Length, first.Revision)));
    }

    [Fact]
    public async Task Captured_unpaired_surrogate_and_literal_replacement_ids_stay_distinct_in_http_and_dashboard()
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var store = (SqliteRunStore)rig.Factory.Store;
        var run = await rig.Factory.SeedRunAsync(RunState.Failed, repo: "cfactory");
        var execution = await store.AddExecutionAsync(run.Id, "implement", "implement", "fixture");
        string[] ids = ["policy\uD800", "policy\uFFFD"];
        var capture = await store.CaptureRuleSnapshotAsync(run.Id, RuleSnapshot.Capture(new RuleSet(
            ids.Select(id => RuleParser.Parse(id, "---\nkind: coding\n---\nFollow policy.\n")).ToArray(), [])));
        await store.SaveRequestPolicyAsync(new(execution.Id, true, RequestDispatchEvidence.RunnerReturned, capture.Revision,
            capture.Inventory.Select(r => new RequestRuleReference(r.Position, r.Revision)).ToArray()));

        var detail = (await rig.Factory.Http.GetFromJsonAsync<RunDetailDto>($"/api/runs/{run.Id}"))!;
        var linkedPolicy = await rig.Hub.Store.GetRunPolicyAsync(run.Id, CancellationToken.None);
        Assert.NotNull(linkedPolicy);
        foreach (var definitions in new[] { detail.CapturedPolicy!.Definitions,
                     Assert.Single(detail.Executions).RequestPolicy!.IncludedRules!, linkedPolicy.CapturedPolicy!.Definitions,
                     linkedPolicy.Executions[execution.Id].IncludedRules! })
        {
            Assert.Equal("utf16-hex", definitions[0].IdEncoding);
            Assert.Null(definitions[1].IdEncoding);
            Assert.Equal(ids, definitions.Select(d => d.IdEncoding is null ? d.Id : DecodeCodeUnits(d.Id)));
        }

        using var ui = new BunitContext();
        var rendered = ui.Render<CFactory.Dashboard.Components.PolicyEvidenceBlock>(p =>
            p.Add(c => c.Detail, detail).Add(c => c.Policy, linkedPolicy));
        foreach (var list in new[] { ".policy-inventory", ".included-policy-rules" })
        {
            var rows = rendered.FindAll($"{list} li");
            Assert.Equal(2, rows.Count);
            Assert.Contains("ID (UTF-16 code units, hex):", rows[0].TextContent);
            Assert.DoesNotContain("ID (UTF-16 code units, hex):", rows[1].TextContent);
            var displayedIds = rendered.FindAll($"{list} .policy-rule-id");
            Assert.Equal(ids[0], DecodeCodeUnits(displayedIds[0].TextContent));
            Assert.Equal(ids[1], displayedIds[1].TextContent);
        }

        static string DecodeCodeUnits(string hex) => new(Enumerable.Range(0, hex.Length / 4)
            .Select(i => (char)Convert.ToUInt16(hex.Substring(i * 4, 4), 16)).ToArray());
    }

    [Fact]
    public async Task Notifier_does_not_throw_or_block_when_dashboard_is_down()
    {
        var runs = new InMemoryRunStore();
        var run = runs.SeedRun("r", "text", RunState.Queued);
        var execution = runs.SeedExecution(run.Id, "summarise", "summariser", "opus");
        var output = new OutputEvent(execution.Id, 1, DateTimeOffset.UtcNow, "text", "x");
        var link = await StartLinkAsync(new Uri($"http://localhost:{TestPorts.Free()}"), runs);
        try
        {
            // Both before the first connect attempt has failed and after several have.
            for (var round = 0; round < 2; round++)
            {
                foreach (var call in new Func<Task>[]
                {
                    () => link.RunChangedAsync(run),
                    () => link.ExecutionChangedAsync(execution),
                    () => link.OutputAppendedAsync(run.Id, output),
                })
                {
                    var clock = Stopwatch.StartNew();
                    await call();
                    Assert.True(clock.ElapsedMilliseconds < 100, $"call took {clock.ElapsedMilliseconds} ms");
                }
                await Task.Delay(500);
            }
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Reconnects_and_resends_state_after_dashboard_restart()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("first", "text", RunState.Queued);
        var hub = await HubHost.StartAsync();
        var port = hub.Port;
        var link = await StartLinkAsync(hub.Url, runs);
        HubHost? second = null;
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            await hub.DisposeAsync();
            runs.SeedRun("added while down", "text", RunState.Queued);
            second = await HubHost.StartAsync(port);

            await WaitForAsync(() => second.Store.FactoryConnected && second.Store.Queue.Count == 2, "state resent");
            Assert.Contains(second.Store.Queue, r => r.Title == "added while down");
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
            if (second is not null) await second.DisposeAsync();
        }
    }

    private static readonly Dictionary<string, RepoConfig> ActionRepos =
        new() { ["cfactory"] = new RepoConfig { Path = @"C:\repos\cfactory" } };

    /// <summary>A started factory whose DashboardLink is connected to an in-process dashboard hub.</summary>
    private sealed class ActionRig : IAsyncDisposable
    {
        private ActionRig(HubHost hub, TestFactory factory)
        {
            Hub = hub;
            Factory = factory;
        }

        public HubHost Hub { get; }
        public TestFactory Factory { get; }

        public static async Task<ActionRig> StartAsync(ICommandRunner? commands = null, bool startScheduler = true,
            long? maxReceiveMessageSize = null)
        {
            var hub = await HubHost.StartAsync(maxReceiveMessageSize: maxReceiveMessageSize);
            var factory = await TestFactory.StartAsync(new FakeAgentRunner(), repos: ActionRepos, commands: commands,
                notifiers: store => [new DashboardLink(hub.Url, store, FastRetry)], startScheduler: startScheduler);
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
            return new ActionRig(hub, factory);
        }

        public Task<RunActionResultDto> InvokeAsync(string method, long id) => Hub.InvokeActionAsync(method, id);

        public async Task<(HttpStatusCode Status, string Error)> PostAsync(long id, string action)
        {
            var response = await Factory.Http.PostAsync($"/api/runs/{id}/{action}", null);
            var body = await response.Content.ReadAsStringAsync();
            var error = body.Length > 0 && body[0] == '{'
                ? System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!
                : "";
            return (response.StatusCode, error);
        }

        public async ValueTask DisposeAsync()
        {
            await Factory.DisposeAsync();
            await Hub.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(HubContract.StopRun)]
    [InlineData(HubContract.ResumeRun)]
    [InlineData(HubContract.ProceedRun)]
    [InlineData(HubContract.CleanRun)]
    [InlineData(HubContract.OpenPullRequest)]
    public async Task An_action_on_a_missing_run_says_not_found(string method)
    {
        await using var rig = await ActionRig.StartAsync();

        var result = await rig.InvokeAsync(method, 999);

        Assert.False(result.Success);
        Assert.Equal("Run #999 not found.", result.Message);
        Assert.Null(result.PullRequestUrl);
    }

    [Fact]
    public async Task The_stores_action_call_reaches_the_factory()
    {
        await using var rig = await ActionRig.StartAsync();
        var paused = await SeedPausedAsync(rig.Factory);

        var result = await rig.Hub.Store.StopRunAsync(paused.Id);
        var missing = await rig.Hub.Store.ResumeRunAsync(999);

        Assert.True(result.Success);
        Assert.Equal($"Stopping run #{paused.Id}.", result.Message);
        Assert.Equal(RunState.Stopped, (await rig.Factory.Store.GetRunAsync(paused.Id))!.State);
        Assert.False(missing.Success);
        Assert.Equal("Run #999 not found.", missing.Message);
    }

    [Fact]
    public async Task FixRun_and_AcceptRun_reach_the_factory_with_the_run_id_and_accept_note()
    {
        await using var rig = await ActionRig.StartAsync();
        var missing = await rig.Hub.Store.FixRunAsync(999, new FixRequest(["1:0"], "note", false));
        Assert.False(missing.Success);
        Assert.Equal("Run #999 not found.", missing.Message);
        var missingAccept = await rig.Hub.Store.AcceptRunAsync(999, new AcceptRequest("note"));
        Assert.Equal("Run #999 not found.", missingAccept.Message);

        var run = await rig.Factory.SeedRunAsync(RunState.Failed, "text", "Failed one", PbiSnapshot.Create("body"), failureReason: "boom");
        var refusedFix = await rig.Hub.Store.FixRunAsync(run.Id, new FixRequest([], null, true));
        Assert.False(refusedFix.Success);
        Assert.Equal($"Run #{run.Id} is Failed. Only a run whose review failed can be sent back.", refusedFix.Message);
        var refusedAccept = await rig.Hub.Store.AcceptRunAsync(run.Id, new AcceptRequest(null));
        Assert.Equal($"Run #{run.Id} is Failed. Only a run whose review failed can be accepted.", refusedAccept.Message);

        var reviewFailed = await rig.Factory.SeedRunAsync(RunState.ReviewFailed, "text", "Review failed", PbiSnapshot.Create("body"),
            failureReason: "review panel round 1: acceptance failed");
        var accepted = await rig.Hub.Store.AcceptRunAsync(reviewFailed.Id, new AcceptRequest("fine"));
        Assert.True(accepted.Success);
        Assert.Equal(RunState.Succeeded, (await rig.Factory.Store.GetRunAsync(reviewFailed.Id))!.State);
        var decision = Assert.Single(await rig.Factory.Store.ListReviewDecisionsAsync(reviewFailed.Id));
        Assert.Equal(ReviewAction.Accept, decision.Action);
        Assert.Equal("fine", decision.Note);
    }

    [Fact]
    public async Task RetryRun_reaches_the_factory_and_maps_the_outcomes()
    {
        await using var rig = await ActionRig.StartAsync();

        var missing = await rig.Hub.InvokeActionAsync(HubContract.RetryRun, 999, new RetryRequest("n"));
        Assert.False(missing.Success);
        Assert.Equal("Run #999 not found.", missing.Message);

        var done = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        var refused = await rig.Hub.InvokeActionAsync(HubContract.RetryRun, done.Id, new RetryRequest(null));
        Assert.False(refused.Success);
        Assert.Contains("Only a failed or stopped run can be retried.", refused.Message);

        var failed = await rig.Factory.SeedRunAsync(RunState.Failed, "text", "Failed", PbiSnapshot.Create("body"), "cfactory",
            @"C:\repos\cfactory", failureReason: "boom");
        var ok = await rig.Hub.InvokeActionAsync(HubContract.RetryRun, failed.Id, new RetryRequest("again"));
        Assert.True(ok.Success);
        Assert.Equal($"Retrying run #{failed.Id}.", ok.Message);
        Assert.NotEqual(RunState.Failed, (await rig.Factory.Store.GetRunAsync(failed.Id))!.State);
    }

    [Theory]
    [InlineData(RunState.Failed)]
    [InlineData(RunState.Stopped)]
    public async Task RetryRun_refuses_unreadable_artifact_policy_without_intervention(RunState state)
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await rig.Factory.SeedRunAsync(state, "text", "Terminal", PbiSnapshot.Create("body"), "cfactory",
            @"C:\repos\cfactory", failureReason: "old failure");
        var artifacts = (IArtifactPolicyStore)rig.Factory.Store;
        await artifacts.CaptureArtifactPolicyAsync(run.Id, ArtifactPolicySnapshot.Capture(null));
        await using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(rig.Factory.Directory, "factory.db")}");
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE artifact_policies SET payload = '{' WHERE run_id = $id";
        cmd.Parameters.AddWithValue("$id", run.Id);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        var result = await rig.Hub.InvokeActionAsync(HubContract.RetryRun, run.Id, new RetryRequest(null));
        Assert.False(result.Success);
        Assert.Contains("Invalid artifact policy payload", result.Message);
        Assert.Equal(state, (await rig.Factory.Store.GetRunAsync(run.Id))!.State);
        Assert.Empty(await rig.Factory.Store.ListInterventionsAsync(run.Id));
        var execution = Assert.Single(await rig.Factory.Store.ListExecutionsAsync(run.Id));
        Assert.Equal("load-rules", execution.Stage);
        Assert.Equal(ExecutionState.Failed, execution.State);
        Assert.Empty(rig.Factory.Workspaces.Calls);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("clean")]
    public async Task RetryRun_forwards_source_qualified_recovery_and_its_actual_result(string mode)
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var (run, source) = await ApiTests.SeedRecoveryTaskAsync(rig.Factory);
        var result = await rig.Hub.InvokeActionAsync(HubContract.RetryRun, run.Id, new RetryRequest("hub note", mode, source));
        if (mode == "resume")
        {
            Assert.False(result.Success);
            Assert.Contains("does not support validated checkpoints", result.Message);
            Assert.DoesNotContain("reset", rig.Factory.Workspaces.Calls);
        }
        else
        {
            Assert.True(result.Success);
            Assert.Equal(RunState.Queued, (await rig.Factory.Store.GetRunAsync(run.Id))!.State);
            Assert.Contains("hub note", (await rig.Factory.Store.ListTasksAsync(run.Id)).Last().Description);
            Assert.Contains("reset", rig.Factory.Workspaces.Calls);
        }
    }

    [Fact]
    public async Task Reliability_report_uses_the_same_filtered_weeks_over_the_link_and_api()
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await ApiTests.SeedFailedRepoRunAsync(rig.Factory);
        await ReliabilityReportTests.SetFinishAsync(rig.Factory, run.Id, new DateTimeOffset(2020, 12, 31, 12, 0, 0, TimeSpan.Zero));
        await rig.Factory.Store.AddTasksAsync(run.Id, 1, [new("Started task", "Not committed", [], [])]);
        var limited = await rig.Factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 1, task: 1);
        await rig.Factory.Store.FinishExecutionAsync(limited.Id, ExecutionState.Limited, 0, 0, "Usage limit");
        // Resuming after the limit reuses the same run, task, stage and attempt number.
        var resumed = await rig.Factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", attempt: 1, task: 1);
        await rig.Factory.Store.AddFeedbackAsync(run.Id, "implement",
            AttemptFeedback.Create(1, "implement", "no-changes", "No changes", "", []), task: 1);
        await rig.Factory.Store.FinishExecutionAsync(resumed.Id, ExecutionState.Failed, 0, 0, "No changes");
        var review = await rig.Factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", attempt: 1, task: 1);
        await rig.Factory.Store.FinishExecutionAsync(review.Id, ExecutionState.Succeeded, 0, 0, null);
        await rig.Factory.Store.AddReviewAsync(run.Id, new Review(1, review.Id, false, "Rejected", [],
            [new(RuleSeverity.Must, "R1", "src/File.cs", 1, "Still blocked", null, Origin: "unresolved")], Task: 1));
        var query = new MetricsQuery(run.Repo, Since: new DateOnly(2020, 12, 31), Until: new DateOnly(2021, 1, 4));
        var linked = await rig.Hub.InvokeQueryAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport, query);
        var http = await ReliabilityReportTests.ReadAsync(rig.Factory, $"?repo={Uri.EscapeDataString(run.Repo!)}&since=2020-12-31&until=2021-01-04");
        Assert.Equal(query, linked.Query);
        Assert.Equal(new ReliabilityRateDto(0, 0, 1, "runs", 0), linked.Total.SuccessRate);
        Assert.Equal(1, linked.Total.Failed);
        Assert.Single(linked.PopulatedWeeks);
        var weeks = linked.EnumerateWeeks().ToList();
        Assert.Equal(new[] { 1, 0 }, weeks.Select(w => w.Outcomes.Runs));
        Assert.Equal(new ReliabilityRateDto(1, 1, 1, "started tasks", 0), linked.TaskMetrics.AllStartedTasks.AttemptsPerStartedTask);
        Assert.Equal(new ReliabilityRejectionCauseDto("implement", "no-changes", 1), Assert.Single(linked.Rejections.BySourceAndReason));
        Assert.Equal(new ReliabilityIncidentCountDto("Limited", 1), Assert.Single(linked.Rejections.ExecutionOnlyByState));
        Assert.Equal(new ReliabilityIncidentCountDto("Failed", 1), Assert.Single(linked.Rejections.AmbiguousFeedbackByState));
        Assert.Equal(new ReliabilitySatisfactionMetricsDto(0, 1), linked.AlreadySatisfied);
        Assert.Equal(new ReliabilityRepairMetricsDto(1, 1, 0, 0, 0, 1, 0, 0, 0, 0, 1), linked.RepairProgress);
        Assert.Empty(linked.FirstRepairCoverage.Cases);
        Assert.Equal(1, linked.FirstRepairCoverage.TotalCases);
        Assert.True(linked.FirstRepairCoverage.CasesTruncated);
        Assert.Equal(1, linked.FirstRepairCoverage.UnknownFindingsByReason["missing-repair"]);
        Assert.Equal("missing-repair", Assert.Single(http.FirstRepairCoverage.Cases).Disposition);
        var expanded = new ReliabilityReportDto(linked.Query, linked.Total, weeks, linked.Legacy, linked.TaskMetrics, linked.Rejections,
            linked.AlreadySatisfied, linked.RepairProgress)
        {
            FirstRepairCoverage = linked.FirstRepairCoverage,
            Convergence = linked.Convergence,
            PanelConsolidation = linked.PanelConsolidation,
        };
        var httpAggregate = http with
        {
            FirstRepairCoverage = http.FirstRepairCoverage with { Cases = [] },
            Convergence = http.Convergence with { RecurrenceCases = [], RepairCases = [] },
            PanelConsolidation = http.PanelConsolidation with { Cases = [], AssignmentIssues = [] },
        };
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(httpAggregate), System.Text.Json.JsonSerializer.Serialize(expanded));

        // The entire supported date range would not fit as one dense SignalR result.
        var wide = await rig.Hub.InvokeQueryAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport,
            query with { Since = DateOnly.MinValue, Until = DateOnly.MaxValue });
        Assert.Equal(DateOnly.MinValue, wide.FirstMonday);
        Assert.Equal(new DateOnly(9999, 12, 27), wide.LastMonday);
        Assert.Equal(Assert.Single(linked.PopulatedWeeks), Assert.Single(wide.PopulatedWeeks));

        var caseQuery = new ReliabilityCaseQuery(query, ReliabilityFigure.ExecutionOnlyIncidents, IsoYear: 2020, IsoWeek: 53,
            State: "Limited");
        var linkedCases = await rig.Hub.InvokeQueryAsync<ReliabilityCasePageDto>(HubContract.GetReliabilityCases, caseQuery);
        var httpCases = await ReliabilityReportTests.ReadCasesAsync(rig.Factory,
            $"?repo={Uri.EscapeDataString(run.Repo!)}&since=2020-12-31&until=2021-01-04&figure=ExecutionOnlyIncidents&isoYear=2020&isoWeek=53&state=Limited");
        Assert.Equal(caseQuery, linkedCases.Query);
        var row = Assert.Single(linkedCases.Cases);
        Assert.Equal(new ReliabilityCaseTarget(run.Id, 1), row.Target);
        Assert.Equal(new ReliabilityEvidenceRef(ReliabilityEvidenceKind.Execution, limited.Id), row.Evidence);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(httpCases), System.Text.Json.JsonSerializer.Serialize(linkedCases));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(2000)]
    public async Task First_repair_contributors_do_not_grow_the_link_message_and_http_sample_is_bounded(int blockers)
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await ApiTests.SeedFailedRepoRunAsync(rig.Factory);
        var finish = new DateTimeOffset(2021, 1, 4, 12, 0, 0, TimeSpan.Zero);
        await ReliabilityReportTests.SetFinishAsync(rig.Factory, run.Id, finish);
        await rig.Factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        var outer = await rig.Factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", 1, 1);
        await rig.Factory.Store.FinishExecutionAsync(outer.Id, ExecutionState.Failed, 0, 0, "review rejected");
        var review = await rig.Factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 1, 1);
        await rig.Factory.Store.FinishExecutionAsync(review.Id, ExecutionState.Succeeded, 0, 0, null);
        var finding = new ReviewFinding(RuleSeverity.Must, null, "PRIVATE-PATH", 1, "PRIVATE-FINDING", null);
        var firstRow = await rig.Factory.Store.AddReviewAsync(run.Id, new Review(1, review.Id, false, "PRIVATE-SUMMARY", [],
            Enumerable.Repeat(finding, blockers).ToArray(), Task: 1));
        await ReliabilityReportTests.SetReviewTimeAsync(rig.Factory, firstRow, finish.AddMinutes(-2));
        var repair = await rig.Factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "m", 2, 1);
        await rig.Factory.Store.FinishExecutionAsync(repair.Id, ExecutionState.Failed, 0, 0, "review rejected");
        var nextReview = await rig.Factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 2, 1);
        await rig.Factory.Store.FinishExecutionAsync(nextReview.Id, ExecutionState.Succeeded, 0, 0, null);
        // Put the only evaluable blocker beyond the HTTP sample.
        var recheck = finding with { Origin = "unresolved", Recheck = new($"R{review.Id}-B{blockers}", "PRIVATE-TRIGGER", "PRIVATE-FAILURE") };
        var nextRow = await rig.Factory.Store.AddReviewAsync(run.Id, new Review(2, nextReview.Id, false, "PRIVATE-SUMMARY", [], [recheck], Task: 1));
        await ReliabilityReportTests.SetReviewTimeAsync(rig.Factory, nextRow, finish.AddMinutes(-1));

        // A legacy review without a task identity is excluded, not an unknown finding.
        var excludedRun = await ApiTests.SeedFailedRepoRunAsync(rig.Factory);
        await ReliabilityReportTests.SetFinishAsync(rig.Factory, excludedRun.Id, finish);
        var excludedReview = await rig.Factory.Store.AddExecutionAsync(excludedRun.Id, "review", "review", "m", 1);
        await rig.Factory.Store.FinishExecutionAsync(excludedReview.Id, ExecutionState.Succeeded, 0, 0, null);
        var excludedRow = await rig.Factory.Store.AddReviewAsync(excludedRun.Id, new Review(1, excludedReview.Id, false, "PRIVATE-SUMMARY", [], [finding]));
        var linked = await rig.Hub.InvokeQueryAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport, new MetricsQuery(run.Repo));
        var http = await ReliabilityReportTests.ReadAsync(rig.Factory, $"?repo={Uri.EscapeDataString(run.Repo!)}");
        foreach (var coverage in new[] { linked.FirstRepairCoverage, http.FirstRepairCoverage })
        {
            Assert.Equal(blockers + 1, coverage.TotalCases);
            Assert.True(coverage.CasesTruncated);
            Assert.Single(coverage.UnknownFindingsByReason);
            Assert.Equal(blockers - 1, coverage.UnknownFindingsByReason["no-linked-disposition"]);
            Assert.Single(coverage.ExcludedHistoriesByReason);
            Assert.Equal(1, coverage.ExcludedHistoriesByReason["unattributed-review"]);
        }
        Assert.Empty(linked.FirstRepairCoverage.Cases);
        Assert.Equal(100, http.FirstRepairCoverage.Cases.Count);
        Assert.Equal(Enumerable.Range(0, 100), http.FirstRepairCoverage.Cases.Select(c => c.FindingIndex!.Value));
        Assert.Equal(1, linked.RepairProgress.FirstRepairEvaluableFindings);
        Assert.Equal(1, linked.RepairProgress.FirstRepairUnresolvedFindings);
        Assert.Equal(0d, linked.RepairProgress.FirstRepairResolutionRate);
        Assert.Equal(blockers - 1, linked.RepairProgress.FirstRepairUnknownFindings);
        Assert.Equal(linked.RepairProgress, http.RepairProgress);
        var payload = System.Text.Json.JsonSerializer.Serialize(linked);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(payload) < 20_000, "Compact report must not serialize contributor volume.");
        Assert.DoesNotContain("PRIVATE-", payload);
        var core = await CFactory.Core.Metrics.ReliabilityReport.LoadAsync(
            (CFactory.Core.Metrics.IReliabilityReader)rig.Factory.Store, new CFactory.Core.Metrics.MetricsFilter(run.Repo));
        var findings = core.FirstRepairCases.Where(c => c.FindingIndex.HasValue).ToArray();
        Assert.Equal(Enumerable.Range(0, blockers), findings.Select(c => c.FindingIndex!.Value));
        Assert.All(findings, c =>
        {
            Assert.Equal(run.Id, c.RunId);
            Assert.Equal(1, c.TaskNumber);
            Assert.Equal(firstRow, c.ReviewId);
            Assert.Equal(review.Id, c.ReviewExecutionId);
        });
        Assert.Equal(new(run.Id, 1, firstRow, review.Id, blockers - 1, "unresolved", repair.Id, nextRow, nextReview.Id, 0),
            Assert.Single(findings, c => c.Disposition == "unresolved"));
        Assert.Equal(new(excludedRun.Id, null, excludedRow, null, null, "unattributed-review"),
            Assert.Single(core.FirstRepairCases, c => c.FindingIndex is null));
    }

    [Theory]
    [InlineData(200)]
    [InlineData(2000)]
    public async Task Convergence_compaction_keeps_nonzero_populations_without_shipping_contributor_arrays(int blockers)
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await rig.Factory.SeedRunAsync(RunState.Failed, repo: "convergence-link");
        await ReliabilityReportTests.SetFinishAsync(rig.Factory, run.Id, new DateTimeOffset(2021, 1, 5, 12, 0, 0, TimeSpan.Zero));
        await rig.Factory.Store.AddTasksAsync(run.Id, 1, [new("Task", "Description", [], [])]);
        var h = new ConvergenceReportTests.History(rig.Factory, run);
        var first = await h.ReviewAsync(1, blockers);
        var source = await h.ReviewAsync(2, blockers, first);
        var prior = await h.OuterAsync(3, "handoff rejected");
        await h.HandoffAsync(3, source, "PRIVATE-CANDIDATE-A", blockers);
        var current = await h.OuterAsync(4, "handoff rejected");
        await h.HandoffAsync(4, source, "PRIVATE-CANDIDATE-A", blockers, comparison: "unchanged");
        var unnumbered = await rig.Factory.Store.AddExecutionAsync(run.Id, "review", "review", "m", 1);
        await rig.Factory.Store.FinishExecutionAsync(unnumbered.Id, ExecutionState.Succeeded, 0, 0, null);
        await rig.Factory.Store.AddReviewAsync(run.Id, new Review(1, unnumbered.Id, true, "PRIVATE-LEGACY", [], []));

        var linked = await rig.Hub.InvokeQueryAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport, new MetricsQuery(run.Repo));
        var http = await ReliabilityReportTests.ReadAsync(rig.Factory, "?repo=convergence-link");
        foreach (var c in new[] { linked.Convergence, http.Convergence })
        {
            Assert.Equal(blockers, c.LinkedRecurringFindings);
            Assert.Equal(0, c.UnknownRecurrenceFindings);
            Assert.Equal(1, c.ExcludedRecurrenceReviews);
            Assert.Equal(1, c.ExcludedReviewsByReason["unattributed-review"]);
            Assert.Equal(3, c.RepairAttempts);
            Assert.Equal(1, c.UnchangedCandidateAttempts);
            Assert.Equal(0, c.ChangedCandidateAttempts);
            Assert.Equal(2, c.UnknownRepairAttempts);
            Assert.Equal(2, c.UnknownRepairsByReason.Values.Sum());
            Assert.Equal(blockers + 1, c.TotalRecurrenceCases);
        }
        Assert.Empty(linked.Convergence.RecurrenceCases);
        Assert.Empty(linked.Convergence.RepairCases);
        Assert.True(linked.Convergence.RecurrenceCasesTruncated);
        Assert.True(linked.Convergence.RepairCasesTruncated);
        Assert.Equal(100, http.Convergence.RecurrenceCases.Count);
        var observed = Assert.Single(http.Convergence.RepairCases, c => c.Disposition == "unchanged-candidate");
        Assert.Equal(current, observed.ExecutionId);
        Assert.Equal(prior, observed.PriorExecutionId);
        var core = await CFactory.Core.Metrics.ReliabilityReport.LoadAsync(
            (CFactory.Core.Metrics.IReliabilityReader)rig.Factory.Store, new CFactory.Core.Metrics.MetricsFilter(run.Repo));
        var recurrence = core.RecurrenceCases.Where(c => c.FindingIndex.HasValue).ToArray();
        Assert.Equal(Enumerable.Range(0, blockers), recurrence.Select(c => c.FindingIndex!.Value));
        Assert.All(recurrence, c =>
        {
            Assert.Equal(first.Execution, c.PriorReviewExecutionId);
            Assert.Equal(source.Execution, c.ReviewExecutionId);
            Assert.Equal(c.FindingIndex, c.PriorFindingIndex);
        });
        var payload = System.Text.Json.JsonSerializer.Serialize(linked);
        Assert.DoesNotContain("PRIVATE-", payload);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(payload) < 20_000);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(2000)]
    public async Task Panel_consolidation_keeps_full_coverage_but_bounds_wire_contributors(int perReviewer)
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await rig.Factory.SeedRunAsync(RunState.Failed, repo: "panel-link");
        await ReliabilityReportTests.SetFinishAsync(rig.Factory, run.Id, new DateTimeOffset(2021, 1, 5, 12, 0, 0, TimeSpan.Zero));
        var h = new PanelConsolidationReportTests.History(rig.Factory, run);
        var findings = Enumerable.Repeat(PanelConsolidationReportTests.Finding(), perReviewer).ToArray();
        var alice = await h.PanelAsync("alice", 1, findings);
        var bob = await h.PanelAsync("bob", 1, findings);
        await h.PanelAsync("broken", 1, [PanelConsolidationReportTests.Finding()], status: ReviewStatus.Error);
        await h.AssignmentAsync(1, Enumerable.Range(0, perReviewer).Select(i => $"{alice.Row}:{i}")
            .Concat(Enumerable.Range(0, perReviewer).Select(i => $"{bob.Row}:{i}")).ToArray());
        await h.AssignmentAsync(1, ["PRIVATE-INVALID-REF"]);
        var linked = await rig.Hub.InvokeQueryAsync<ReliabilityLinkReportDto>(HubContract.GetReliabilityReport, new MetricsQuery(run.Repo));
        var http = await ReliabilityReportTests.ReadAsync(rig.Factory, "?repo=panel-link");
        foreach (var p in new[] { linked.PanelConsolidation, http.PanelConsolidation })
        {
            Assert.Equal(2 * perReviewer, p.SourceFindings);
            Assert.Equal(2 * perReviewer, p.MappedSourceFindings);
            Assert.Equal(2 * perReviewer, p.SupportedSourceFindings);
            Assert.Equal(1, p.SupportedGroups);
            Assert.Equal(1, p.ConsolidatedGroups);
            Assert.Equal(2 * perReviewer - 1, p.SourceReduction);
            Assert.Equal(1, p.ExcludedPanelReviews);
            Assert.Equal(1, p.ExcludedReviewsByReason["unavailable-panel-review"]);
            Assert.Equal(1, p.InvalidAssignments);
            Assert.Equal(1, p.TotalAssignmentIssues);
            Assert.Equal(2 * perReviewer + 1, p.TotalFindingCases);
            Assert.Equal(0, p.UnknownMappingFindings);
            Assert.Equal(0, p.UnknownGroupingFindings);
            Assert.True(p.CasesTruncated);
        }
        Assert.Empty(linked.PanelConsolidation.Cases);
        Assert.Empty(linked.PanelConsolidation.AssignmentIssues);
        Assert.True(linked.PanelConsolidation.AssignmentIssuesTruncated);
        Assert.Equal(100, http.PanelConsolidation.Cases.Count);
        Assert.Single(http.PanelConsolidation.AssignmentIssues);
        var core = await CFactory.Core.Metrics.ReliabilityReport.LoadAsync(
            (CFactory.Core.Metrics.IReliabilityReader)rig.Factory.Store, new CFactory.Core.Metrics.MetricsFilter(run.Repo));
        var sourceCases = core.PanelFindingCases.Where(c => c.FindingIndex.HasValue).ToArray();
        Assert.Equal(2 * perReviewer, sourceCases.Length);
        foreach (var source in new[] { alice, bob })
            Assert.Equal(Enumerable.Range(0, perReviewer), sourceCases.Where(c => c.ReviewId == source.Row)
                .Select(c => c.FindingIndex!.Value).Order());
        Assert.All(sourceCases, row => { Assert.Equal(alice.Row, row.GroupReviewId); Assert.Equal(0, row.GroupFindingIndex); });
        var payload = System.Text.Json.JsonSerializer.Serialize(linked);
        Assert.DoesNotContain("PRIVATE-", payload);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(payload) < 20_000);
    }

    [Fact]
    public async Task Open_run_detail_reads_an_http_report_when_the_same_run_succeeds()
    {
        await using var hub = await HubHost.StartAsync();
        DashboardLink link = null!;
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false,
            notifiers: store => [link = new DashboardLink(hub.Url, store, FastRetry)]);
        await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");
        var run = await ApiTests.SeedFailedRepoRunAsync(factory);
        await link.RunChangedAsync(run);
        using var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddFactoryHub();
        ui.Services.AddSingleton(hub.Store);
        var page = ui.Render<RunDetail>(p => p.Add(c => c.Id, run.Id));
        var wait = TimeSpan.FromSeconds(10);
        page.WaitForAssertion(() => Assert.Equal("Not reported", page.Find(".external-completion-marker").TextContent), wait);

        const string note = "saved through HTTP while this page was open";
        using var saved = await factory.Http.PostAsJsonAsync($"/api/runs/{run.Id}/external-completion", new ExternalCompletionRequest(true, note));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Queued);
        await factory.Store.SetRunStateAsync(run.Id, RunState.Running);
        var succeeded = await factory.Store.SetRunStateAsync(run.Id, RunState.Succeeded);
        await link.RunChangedAsync(succeeded);

        // The same mounted page gets only the final snapshot; no refresh, reconnect or local submit.
        page.WaitForAssertion(() =>
        {
            Assert.Contains("Succeeded", page.Find(".run-header").TextContent);
            Assert.Equal("Reported completed outside factory", page.Find(".external-completion-marker").TextContent);
            Assert.Equal(note, Assert.Single(page.FindAll(".external-completion-history .external-completion-evidence")).TextContent);
            Assert.Empty(page.FindAll(".external-completion-note, .external-completion-save, .external-completion-correct, .external-completion-withdraw"));
        }, wait);
    }

    [Fact]
    public async Task External_completion_action_and_history_roundtrip_through_the_dashboard_link_and_api()
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var run = await ApiTests.SeedFailedRepoRunAsync(rig.Factory);
        var path = $"/api/runs/{run.Id}/external-completion";
        Task<ExternalCompletionHistoryDto> ReadAsync() => ReadExternalCompletionOverLinkAsync(rig.Hub, run.Id);
        Task<RunActionResultDto> WriteAsync(ExternalCompletionRequest request, long? id = null) =>
            rig.Hub.Store.SetExternalCompletionAsync(id ?? run.Id, rig.Hub.Store.ConnectionGeneration, request);

        var empty = await ReadAsync();
        Assert.Equal(run.Id, empty.RunId);
        Assert.False(empty.Reported);
        Assert.Empty(empty.Revisions);
        Assert.Null(await rig.Hub.InvokeQueryAsync<ExternalCompletionMarkerDto?>(HubContract.GetExternalCompletion, 999L));
        var missing = await WriteAsync(new(true), 999);
        Assert.False(missing.Success);
        Assert.Equal("Run #999 not found.", missing.Message);
        Assert.False(missing.ExternalCompletionIneligible);
        var textRun = await rig.Factory.SeedRunAsync(RunState.Stopped);
        var refused = await WriteAsync(new(true), textRun.Id);
        Assert.False(refused.Success);
        Assert.True(refused.ExternalCompletionIneligible);

        const string note = " <ref>\r\n\0é ";
        var result = await WriteAsync(new(true, note));
        Assert.True(result.Success);
        Assert.Equal("Reported completed outside factory", result.Message);
        Assert.False((await WriteAsync(new(null))).Success);
        Assert.False((await WriteAsync(new(false, " "))).Success);
        Assert.True((await WriteAsync(new(true, note))).Success);
        var linked = await ReadAsync();
        Assert.True(linked.Reported);
        var report = Assert.Single(linked.Revisions);
        Assert.Equal(note, report.Note);
        var viaApi = await rig.Factory.Http.GetFromJsonAsync<ExternalCompletionHistoryDto>(path);
        Assert.NotNull(viaApi);
        Assert.True(viaApi.Reported);
        Assert.Equal(report, Assert.Single(viaApi.Revisions));

        using var withdrawal = await rig.Factory.Http.PostAsJsonAsync(path, new ExternalCompletionRequest(false));
        Assert.Equal(HttpStatusCode.OK, withdrawal.StatusCode);
        var equivalent = await WriteAsync(new(false, ""));
        Assert.True(equivalent.Success);
        Assert.Equal("Not reported", equivalent.Message);
        var history = await ReadAsync();
        Assert.False(history.Reported);
        Assert.Collection(history.Revisions, r => Assert.Equal(report, r), r =>
        {
            Assert.False(r.Reported);
            Assert.Null(r.Note);
            Assert.True(r.Id > report.Id);
        });
        Assert.Empty(await rig.Factory.Store.ListInterventionsAsync(run.Id));
        Assert.Empty(await rig.Factory.Store.ListExecutionsAsync(run.Id));
        Assert.Empty(rig.Factory.Workspaces.Calls);
    }

    [Fact]
    public async Task External_completion_link_reads_large_notes_and_all_history_pages_after_withdrawal()
    {
        const int hubLimit = 128 * 1024;
        await using var rig = await ActionRig.StartAsync(startScheduler: false, maxReceiveMessageSize: hubLimit);
        var run = await ApiTests.SeedFailedRepoRunAsync(rig.Factory);
        var path = $"/api/runs/{run.Id}/external-completion";
        // The emoji crosses a chunk boundary, and this one note alone exceeds the hub message limit.
        var largeNote = new string('a', 32 * 1024 - 1) + "😀\0\r\n" + new string('b', 100 * 1024);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(largeNote) > hubLimit);
        await PostAsync(new(true, largeNote));
        var largeMarker = await rig.Hub.InvokeQueryAsync<ExternalCompletionMarkerDto>(HubContract.GetExternalCompletion, run.Id);
        Assert.True(largeMarker.Reported);
        Assert.NotNull(largeMarker.LatestRevisionId);
        for (var i = 0; i < 32; i++) await PostAsync(new(true, $"Correction {i}"));
        var reported = await rig.Hub.InvokeQueryAsync<ExternalCompletionMarkerDto>(HubContract.GetExternalCompletion, run.Id);
        Assert.True(reported.Reported);
        Assert.NotNull(reported.LatestRevisionId);
        var firstPage = await rig.Hub.InvokeQueryAsync<ExternalCompletionPageDto>(HubContract.ListExternalCompletionRevisions,
            new ExternalCompletionPageQuery(run.Id, 0, reported.LatestRevisionId.Value));
        Assert.Equal(32, firstPage.Revisions.Count);
        Assert.Equal(largeMarker.LatestRevisionId, (long?)firstPage.Revisions[0].Id);
        Assert.Equal((long?)firstPage.Revisions[^1].Id, firstPage.NextAfterRevisionId);

        await PostAsync(new(false));
        var tailOfOriginalSnapshot = await rig.Hub.InvokeQueryAsync<ExternalCompletionPageDto>(
            HubContract.ListExternalCompletionRevisions,
            new ExternalCompletionPageQuery(run.Id, firstPage.Revisions[^1].Id, reported.LatestRevisionId.Value));
        Assert.Equal(reported.LatestRevisionId, (long?)Assert.Single(tailOfOriginalSnapshot.Revisions).Id);
        Assert.Null(tailOfOriginalSnapshot.NextAfterRevisionId);

        var viaLink = await ReadExternalCompletionOverLinkAsync(rig.Hub, run.Id);
        var viaApi = await rig.Factory.Http.GetFromJsonAsync<ExternalCompletionHistoryDto>(path);
        Assert.NotNull(viaApi);
        Assert.False(viaLink.Reported);
        Assert.Equal(34, viaLink.Revisions.Count);
        Assert.Equal(largeNote, viaLink.Revisions[0].Note);
        Assert.Equal(viaApi.Revisions.ToArray(), viaLink.Revisions.ToArray());
        Assert.Null(await rig.Hub.InvokeQueryAsync<byte[]?>(HubContract.GetExternalCompletionNoteChunk,
            new ExternalCompletionNoteQuery(run.Id + 1, viaLink.Revisions[0].Id, 0)));

        async Task PostAsync(ExternalCompletionRequest request)
        {
            using var response = await rig.Factory.Http.PostAsJsonAsync(path, request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
    }

    private static async Task<ExternalCompletionHistoryDto> ReadExternalCompletionOverLinkAsync(HubHost hub, long runId)
    {
        var history = await hub.Store.GetExternalCompletionAsync(runId, hub.Store.ConnectionGeneration, CancellationToken.None);
        return Assert.IsType<ExternalCompletionHistoryDto>(history);
    }

    [Fact]
    public async Task GetMetrics_and_GetScorecard_over_the_link_equal_the_API()
    {
        await using var rig = await ActionRig.StartAsync();
        var done = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        await ApiTests.SeedFailedRepoRunAsync(rig.Factory);

        var query = new MetricsQuery(null, null, new DateOnly(2000, 1, 1), new DateOnly(2100, 1, 1));
        var viaLink = await rig.Hub.InvokeQueryAsync<MetricsDto>(HubContract.GetMetrics, query);
        var viaApi = await rig.Factory.Http.GetFromJsonAsync<MetricsDto>("/api/metrics?since=2000-01-01&until=2100-01-01");
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(viaApi), System.Text.Json.JsonSerializer.Serialize(viaLink));
        Assert.True(viaLink.Total.Runs >= 2);

        var cardLink = await rig.Hub.InvokeQueryAsync<ScorecardDto>(HubContract.GetScorecard, done.Id);
        var cardApi = await rig.Factory.Http.GetFromJsonAsync<ScorecardDto>($"/api/runs/{done.Id}/scorecard");
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(cardApi), System.Text.Json.JsonSerializer.Serialize(cardLink));
    }

    [Fact]
    public async Task UnblockRun_reaches_the_factory_and_maps_the_outcomes()
    {
        await using var rig = await ActionRig.StartAsync();

        var missing = await rig.Hub.InvokeActionAsync(HubContract.UnblockRun, 999, new UnblockRequest("n"));
        Assert.False(missing.Success);
        Assert.Equal("Run #999 not found.", missing.Message);

        var done = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        var refused = await rig.Hub.InvokeActionAsync(HubContract.UnblockRun, done.Id, new UnblockRequest(null));
        Assert.False(refused.Success);
        Assert.Contains("Only a blocked run can be unblocked.", refused.Message);

        var blocked = await BlockedRunTests.SeedBlockedRunAsync(rig.Factory);
        var ok = await rig.Hub.InvokeActionAsync(HubContract.UnblockRun, blocked.Id, new UnblockRequest("ready"));
        Assert.True(ok.Success);
        Assert.Equal($"Unblocking run #{blocked.Id}.", ok.Message);
        Assert.Equal("ready", Assert.Single(await rig.Factory.Store.ListUnblocksAsync(blocked.Id)).Note);
    }

    private static async Task<Run> SeedPausedAsync(TestFactory factory)
    {
        return await factory.SeedRunAsync(RunState.Paused, "text", "Paused one", PbiSnapshot.Create("body"),
            resumeAt: DateTimeOffset.UtcNow.AddHours(1));
    }

    [Fact]
    public async Task Queue_hold_actions_publish_live_updates_and_share_api_refusals()
    {
        await using var rig = await ActionRig.StartAsync(startScheduler: false);
        var queued = await rig.Factory.SeedRunAsync(RunState.Queued);
        var store = rig.Hub.Store;

        Assert.True((await store.HoldRunAsync(queued.Id)).Success);
        await WaitForAsync(() => store.Queue.Any(r => r.Id == queued.Id && r.IsHeld), "held in queue");
        Assert.Empty(store.Active);

        using var unheldResponse = await rig.Factory.Http.PostAsync($"/api/runs/{queued.Id}/unhold", null);
        unheldResponse.EnsureSuccessStatusCode();
        var unheld = (await unheldResponse.Content.ReadFromJsonAsync<RunDto>())!;
        Assert.Equal(("Queued", false), (unheld.State, unheld.IsHeld));
        await WaitForAsync(() => store.Queue.Any(r => r.Id == queued.Id && !r.IsHeld), "unheld in queue");

        using var heldResponse = await rig.Factory.Http.PostAsync($"/api/runs/{queued.Id}/hold", null);
        heldResponse.EnsureSuccessStatusCode();
        Assert.True((await heldResponse.Content.ReadFromJsonAsync<RunDto>())!.IsHeld);
        Assert.True((await store.UnholdRunAsync(queued.Id)).Success);
        Assert.False((await rig.Factory.Store.GetRunAsync(queued.Id))!.IsHeld);

        var stopped = await rig.Factory.SeedRunAsync(RunState.Stopped);
        var refused = await store.HoldRunAsync(stopped.Id);
        Assert.False(refused.Success);
        Assert.Equal((HttpStatusCode.Conflict, refused.Message), await rig.PostAsync(stopped.Id, "hold"));
        Assert.False((await store.UnholdRunAsync(999)).Success);
        Assert.Equal(HttpStatusCode.NotFound, (await rig.PostAsync(999, "unhold")).Status);
    }

    [Fact]
    public async Task StopRun_stops_a_paused_run_and_refuses_a_finished_one_like_the_api()
    {
        await using var rig = await ActionRig.StartAsync();
        var paused = await SeedPausedAsync(rig.Factory);

        var stopped = await rig.InvokeAsync(HubContract.StopRun, paused.Id);

        Assert.True(stopped.Success);
        Assert.Equal($"Stopping run #{paused.Id}.", stopped.Message);
        Assert.Equal(RunState.Stopped, (await rig.Factory.Store.GetRunAsync(paused.Id))!.State);

        var finished = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        var refused = await rig.InvokeAsync(HubContract.StopRun, finished.Id);
        Assert.False(refused.Success);
        Assert.Equal($"Run #{finished.Id} has already finished.", refused.Message);
        Assert.Equal(HttpStatusCode.Conflict, (await rig.PostAsync(finished.Id, "stop")).Status);
    }

    [Fact]
    public async Task ResumeRun_resumes_a_paused_run_and_refuses_a_finished_one_like_the_api()
    {
        await using var rig = await ActionRig.StartAsync();
        var paused = await SeedPausedAsync(rig.Factory);

        var resumed = await rig.InvokeAsync(HubContract.ResumeRun, paused.Id);

        Assert.True(resumed.Success);
        Assert.Equal($"Resuming run #{paused.Id}.", resumed.Message);

        var finished = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        var refused = await rig.InvokeAsync(HubContract.ResumeRun, finished.Id);
        var api = await rig.PostAsync(finished.Id, "resume");
        Assert.False(refused.Success);
        Assert.Equal($"Run #{finished.Id} is Succeeded. Only a paused run can be resumed.", refused.Message);
        Assert.Equal((HttpStatusCode.Conflict, refused.Message), api);
    }

    [Fact]
    public async Task ProceedRun_queues_a_new_run_and_refuses_a_run_that_needs_no_clarification_like_the_api()
    {
        await using var rig = await ActionRig.StartAsync();
        var original = await ApiTests.SeedNeedsClarificationAsync(rig.Factory);

        var proceeded = await rig.InvokeAsync(HubContract.ProceedRun, original.Id);

        Assert.True(proceeded.Success);
        Assert.StartsWith("Queued run #", proceeded.Message);
        Assert.Contains("Add a logout button", proceeded.Message);

        var finished = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);
        var refused = await rig.InvokeAsync(HubContract.ProceedRun, finished.Id);
        Assert.False(refused.Success);
        Assert.Equal($"Run #{finished.Id} is Succeeded. Only a run that needs clarification can be proceeded.", refused.Message);
        Assert.Equal((HttpStatusCode.Conflict, refused.Message), await rig.PostAsync(finished.Id, "proceed"));
    }

    [Fact]
    public async Task Each_hub_action_records_exactly_one_intervention_and_proceed_records_both_runs()
    {
        await using var rig = await ActionRig.StartAsync();
        var factory = rig.Factory;

        var toStop = await SeedPausedAsync(factory);
        Assert.True((await rig.InvokeAsync(HubContract.StopRun, toStop.Id)).Success);
        Assert.Equal(["stop"], await ApiTests.InterventionKindsAsync(factory, toStop.Id));

        var toResume = await SeedPausedAsync(factory);
        Assert.True((await rig.InvokeAsync(HubContract.ResumeRun, toResume.Id)).Success);
        Assert.Equal(["resume"], await ApiTests.InterventionKindsAsync(factory, toResume.Id));

        var failed = await ApiTests.SeedFailedRepoRunAsync(factory);
        Assert.True((await rig.Hub.InvokeActionAsync(HubContract.RetryRun, failed.Id, new RetryRequest("again"))).Success);
        Assert.Equal(["retry"], await ApiTests.InterventionKindsAsync(factory, failed.Id));

        var toAccept = await ApiTests.SeedReviewFailedTextRunAsync(factory);
        Assert.True((await rig.Hub.Store.AcceptRunAsync(toAccept.Id, new AcceptRequest("fine"))).Success);
        Assert.Equal(["accept"], await ApiTests.InterventionKindsAsync(factory, toAccept.Id));

        var toFix = await ApiTests.SeedReviewFailedForFixAsync(factory);
        Assert.True((await rig.Hub.Store.FixRunAsync(toFix.Id, new FixRequest([], null, true))).Success);
        Assert.Equal(["fix"], await ApiTests.InterventionKindsAsync(factory, toFix.Id));

        var original = await ApiTests.SeedNeedsClarificationAsync(factory);
        Assert.True((await rig.InvokeAsync(HubContract.ProceedRun, original.Id)).Success);
        var newRun = Assert.Single(await factory.Store.ListRunsAsync(), r => r.ProceedsFrom == original.Id);
        Assert.Equal(["proceed"], await ApiTests.InterventionKindsAsync(factory, newRun.Id));
        Assert.Equal(["proceed"], await ApiTests.InterventionKindsAsync(factory, original.Id));
    }

    [Fact]
    public async Task Refused_not_found_clean_and_pull_request_hub_actions_record_no_intervention()
    {
        await using var rig = await ActionRig.StartAsync();
        var done = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);

        Assert.False((await rig.InvokeAsync(HubContract.StopRun, done.Id)).Success);
        Assert.False((await rig.InvokeAsync(HubContract.ResumeRun, done.Id)).Success);
        Assert.False((await rig.InvokeAsync(HubContract.ProceedRun, done.Id)).Success);
        Assert.False((await rig.Hub.InvokeActionAsync(HubContract.RetryRun, done.Id, new RetryRequest(null))).Success);
        Assert.False((await rig.Hub.Store.FixRunAsync(done.Id, new FixRequest([], null, true))).Success);
        Assert.False((await rig.Hub.Store.AcceptRunAsync(done.Id, new AcceptRequest(null))).Success);
        Assert.False((await rig.InvokeAsync(HubContract.StopRun, 999)).Success);
        await rig.InvokeAsync(HubContract.OpenPullRequest, done.Id);
        Assert.True((await rig.InvokeAsync(HubContract.CleanRun, done.Id)).Success);

        Assert.Empty(await rig.Factory.Store.ListInterventionsAsync(done.Id));
        Assert.Empty(await rig.Factory.Store.ListInterventionsAsync(999));
    }

    [Fact]
    public async Task CleanRun_removes_the_worktree_and_then_refuses_like_the_api()
    {
        await using var rig = await ActionRig.StartAsync();
        var run = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);

        var cleaned = await rig.InvokeAsync(HubContract.CleanRun, run.Id);

        Assert.True(cleaned.Success);
        Assert.Equal($"Removed worktree of run #{run.Id}. Branch cfactory/run-{run.Id} was kept.", cleaned.Message);
        Assert.Null((await rig.Factory.Store.GetRunAsync(run.Id))!.WorktreePath);

        var refused = await rig.InvokeAsync(HubContract.CleanRun, run.Id);
        Assert.False(refused.Success);
        Assert.Equal($"Run #{run.Id} has no worktree.", refused.Message);
        Assert.Equal((HttpStatusCode.Conflict, refused.Message), await rig.PostAsync(run.Id, "clean"));
    }

    [Fact]
    public async Task OpenPullRequest_returns_the_url_and_then_refuses_like_the_api()
    {
        await using var rig = await ActionRig.StartAsync(new ScriptedAz(new FakeCommandRunner(), ApiTests.AzJson));
        var run = await ApiTests.SeedSucceededRepoRunAsync(rig.Factory);

        var opened = await rig.InvokeAsync(HubContract.OpenPullRequest, run.Id);

        Assert.True(opened.Success);
        Assert.Equal(ApiTests.PrUrl, opened.PullRequestUrl);
        Assert.Equal($"Opened draft pull request #42 for run #{run.Id}: {ApiTests.PrUrl}", opened.Message);

        var refused = await rig.InvokeAsync(HubContract.OpenPullRequest, run.Id);
        Assert.False(refused.Success);
        Assert.Null(refused.PullRequestUrl);
        Assert.Equal($"Run #{run.Id} already has a pull request: {ApiTests.PrUrl}", refused.Message);
        Assert.Equal((HttpStatusCode.Conflict, refused.Message), await rig.PostAsync(run.Id, "pull-request"));
    }

    [Fact]
    public async Task Actions_report_not_ready_while_the_link_has_no_action_service()
    {
        var runs = new InMemoryRunStore();
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        try
        {
            await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

            var result = await hub.InvokeActionAsync(HubContract.StopRun, 1);

            Assert.False(result.Success);
            Assert.Contains("not ready", result.Message);
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Dashboard_flags_disconnect_when_factory_stops()
    {
        var runs = new InMemoryRunStore();
        runs.SeedRun("r", "text", RunState.Queued);
        await using var hub = await HubHost.StartAsync();
        var link = await StartLinkAsync(hub.Url, runs);
        await WaitForAsync(() => hub.Store.FactoryConnected, "factory connected");

        await link.StopAsync(CancellationToken.None);

        await WaitForAsync(() => !hub.Store.FactoryConnected, "disconnect flagged");
        Assert.Single(hub.Store.Queue);
    }
}
