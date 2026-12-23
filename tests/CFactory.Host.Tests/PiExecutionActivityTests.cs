using System.Text.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using CFactory.Storage;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

public sealed class PiExecutionActivityTests : IAsyncDisposable
{
    private sealed class Clock : TimeProvider
    {
        public static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddYears(60);
        public int Seconds;
        public override DateTimeOffset GetUtcNow() => Start.AddSeconds(Seconds);
    }

    private readonly Clock clock = new();
    private readonly string root = Directory.CreateTempSubdirectory("pi-live-").FullName;
    private SqliteRunStore? store;
    private PiExecutionActivities slots = null!;
    private FactoryConfig config = null!;
    private long runId;

    private FactoryConfig Load(int? seconds)
    {
        var pi = new Dictionary<string, object> { ["defaultModel"] = "fixture" };
        if (seconds.HasValue) pi["heartbeatIntervalSeconds"] = seconds.Value;
        File.WriteAllText(ConfigLoader.ConfigPath(root), JsonSerializer.Serialize(new { agentBackend = "pi", pi }));
        return ConfigLoader.Load(root);
    }

    [Theory]
    [InlineData("", 60)]
    [InlineData(",\"providerSilenceWarningSeconds\":12", 12)]
    [InlineData(",\"providerSilenceWarningSeconds\":0", null)]
    [InlineData(",\"providerSilenceWarningSeconds\":-1", null)]
    [InlineData(",\"providerSilenceWarningSeconds\":1.5", null)]
    [InlineData(",\"providerSilenceWarningSeconds\":\"12\"", null)]
    public void Provider_silence_threshold_is_validated_when_loading_config(string setting, int? expected)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(root),
            "{\"agentBackend\":\"pi\",\"pi\":{\"defaultModel\":\"fixture\"" + setting + "}}");
        if (expected is int seconds)
            Assert.Equal(seconds, ConfigLoader.Load(root).Pi!.ProviderSilenceWarningSeconds);
        else
            Assert.Contains("providerSilenceWarningSeconds", Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(root)).Message);
    }

    [Theory]
    [InlineData("", 120)]
    [InlineData(",\"inactivityTimeoutSeconds\":0", 0)]
    [InlineData(",\"inactivityTimeoutSeconds\":1", 1)]
    [InlineData(",\"inactivityTimeoutSeconds\":2147483", 2147483)]
    [InlineData(",\"inactivityTimeoutSeconds\":2147484", null)]
    [InlineData(",\"inactivityTimeoutSeconds\":-1", null)]
    [InlineData(",\"inactivityTimeoutSeconds\":1.5", null)]
    [InlineData(",\"inactivityTimeoutSeconds\":\"120\"", null)]
    [InlineData(",\"inactivityTimeoutSeconds\":null", null)]
    [InlineData(",\"inactivityTimeoutSeconds\":2147483648", null)]
    public void Inactivity_timeout_is_validated_when_loading_config(string setting, int? expected)
    {
        File.WriteAllText(ConfigLoader.ConfigPath(root),
            "{\"agentBackend\":\"pi\",\"pi\":{\"defaultModel\":\"fixture\"" + setting + "}}");
        if (expected is int seconds)
        {
            var config = ConfigLoader.Load(root);
            Assert.Equal(seconds, config.Pi!.InactivityTimeoutSeconds);
            config.Save(ConfigLoader.ConfigPath(root));
            Assert.Equal(seconds, ConfigLoader.Load(root).Pi!.InactivityTimeoutSeconds);
        }
        else
            Assert.Contains("inactivityTimeoutSeconds", Assert.Throws<ConfigInvalidException>(() => ConfigLoader.Load(root)).Message);
    }

    private async Task Setup(int? seconds = null)
    {
        config = Load(seconds);
        slots = new(clock);
        store = new(Path.Combine(root, "run.db"), TimeProvider.System);
        await store.InitializeAsync();
        runId = (await store.AddRunAsync("text", "fixture", PbiSnapshot.Create("test"), agentBackend: AgentBackends.Pi)).Id;
        var worker = Directory.CreateDirectory(Path.Combine(root, "pi", "worker"));
        File.WriteAllText(Path.Combine(worker.FullName, "worker.mjs"), """
            import {createInterface} from 'node:readline';
            const input = createInterface({input:process.stdin});
            const line = await input[Symbol.asyncIterator]().next();
            const request = JSON.parse(line.value);
            const send = x => console.log(JSON.stringify(x));
            const marker = text => send({type:'output',kind:'text',text});
            const activity = fields => send({type:'activity', ...fields});
            const beat = () => activity({signal:'heartbeat'});
            const progress = () => activity({signal:'progress',phase:'streaming'});
            const scenario = request.prompt;
            marker(String(request.heartbeatIntervalSeconds));
            if (scenario === 'timing') {
                activity({signal:'phase',phase:'waiting'}); marker('waiting');
                progress(); marker('progress'); beat(); marker('first'); beat(); marker('second');
            } else if (scenario === 'flood') {
                for(let i=0;i<5000;i++){ progress(); beat(); }
            } else if (scenario === 'other') {
                activity({signal:'phase',phase:'backoff',retry:2});
            } else if (scenario === 'privacy') {
                activity({signal:'phase',phase:'tools',tools:['sentinel-tool'],retry:'sentinel-retry',
                    args:'sentinel-args',result:'sentinel-result',payload:'sentinel-payload',reasoning:'sentinel-private'});
                marker('filtered');
                activity({signal:'phase',phase:'tools',tools:['workspace_read'],executionId:9999,
                    metadata:{'sentinel-key':['sentinel-nested']},args:'sentinel-live-args'});
            }
            // Result ends the output stream: only late activity is legal after it.
            marker('live');
            send({type:'result',success:true,finalText:'done'});
            if(scenario !== 'legacy') { beat(); progress(); }
            input.close(); process.stdin.destroy();
            """);
    }

    // Observe after the real dispatch has appended each public marker. Blocking
    // this callback also holds the stdout reader before its next protocol record.
    private sealed class Observe(IAgentRunner runner, Func<string, PiExecutionActivity, Task> marker) : IAgentRunner
    {
        public async Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> output, CancellationToken ct)
        {
            var slot = Assert.IsType<PiExecutionActivity>(request.PiActivity);
            return await runner.RunAsync(request, async line =>
            {
                await output(line);
                await marker(line.Text, slot);
            }, ct);
        }
    }

    private Task<string[]> Dispatch(string scenario, Func<string, PiActivitySnapshot, Task> inspect) => Dispatch(runId, scenario, inspect);

    private async Task<string[]> Dispatch(long targetRunId, string scenario, Func<string, PiActivitySnapshot, Task> inspect)
    {
        long id = 0;
        PiExecutionActivity? captured = null;
        PiActivitySnapshot? last = null;
        var observed = new List<string>();
        var runner = new Observe(CliContext.CreateAgentRunner(config, root), async (text, slot) =>
        {
            observed.Add(text);
            captured = slot;
            var live = Assert.IsType<PiActivitySnapshot>(slots.GetSnapshot(id));
            Assert.Same(slot.Snapshot, live);
            if (text == "live") last = live;
            await inspect(text, live);
        });
        var steps = new StepRunner(store!, runner, new FakeWorkspaceProvider(), config, _ => Task.CompletedTask, piActivities: slots);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var answer = await steps.RunExecutionAsync<string>(targetRunId, null, scenario, "investigate", "fixture", 1,
            "header", [], null, async () =>
            {
                id = (await store!.ListExecutionsAsync(targetRunId)).Single(e => e.Stage == scenario).Id;
                return new PreparedAgentRequest(new("investigate", "fixture", scenario, root));
            }, (_, result, _) => Task.FromResult((result.FinalText!, ExecutionState.Succeeded, (string?)null)), limit.Token);
        Assert.Equal("done", answer);
        Assert.NotNull(last);
        Assert.Same(last, captured!.Snapshot);
        Assert.Null(slots.GetSnapshot(id));
        var rows = await store!.ListOutputAsync(id);
        Assert.Equal(new[] { "header" }.Concat(observed), rows.Select(r => r.Text));
        Assert.DoesNotContain("sentinel", JsonSerializer.Serialize(new { rows, observed, last, executions = await store.ListExecutionsAsync(targetRunId) }));
        return observed.ToArray();
    }

    [Fact]
    public void New_wait_does_not_inherit_start_time_when_the_previous_end_was_not_observed()
    {
        var slot = new PiExecutionActivity(clock);
        slot.Publish("waiting", "phase", [], null);
        clock.Seconds = 20;
        slot.Publish(null, "heartbeat", null, null);
        Assert.Equal(Clock.Start, slot.Snapshot.PhaseStartedAt);
        clock.Seconds = 30;
        slot.Publish("waiting", "phase", [], null);
        Assert.Equal(Clock.Start.AddSeconds(30), slot.Snapshot.PhaseStartedAt);
    }

    [Theory]
    [InlineData(null, "15")]
    [InlineData(7, "7")]
    public async Task Snapshot_times_follow_evidence_not_heartbeat(int? seconds, string expected)
    {
        await Setup(seconds);
        var rows = await Dispatch("timing", (marker, snapshot) =>
        {
            var start = Clock.Start;
            switch (marker)
            {
                case "waiting":
                    Assert.Equal(new PiActivitySnapshot("waiting", start, null, null), snapshot);
                    clock.Seconds = 4;
                    break;
                case "progress":
                    Assert.Equal(new PiActivitySnapshot("streaming", start.AddSeconds(4), start.AddSeconds(4), null), snapshot);
                    clock.Seconds = 7;
                    break;
                case "first": case "second":
                    Assert.Equal(new PiActivitySnapshot("streaming", start.AddSeconds(4), start.AddSeconds(4),
                        start.AddSeconds(marker == "first" ? 7 : 9)), snapshot);
                    clock.Seconds += 2;
                    break;
            }
            return Task.CompletedTask;
        });
        Assert.Equal([expected, "waiting", "progress", "first", "second", "live"], rows);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(2147484)]
    public void Invalid_heartbeat_interval_is_rejected(int seconds) =>
        Assert.Contains("heartbeatIntervalSeconds", Assert.Throws<ConfigInvalidException>(() => Load(seconds)).Message);

    [Fact]
    public async Task Legacy_worker_has_unknown_activity()
    {
        await Setup();
        Assert.Equal(["15", "live"], await Dispatch("legacy", (_, snapshot) =>
        {
            Assert.Equal(new PiActivitySnapshot(null, null, null, null), snapshot);
            return Task.CompletedTask;
        }));
    }

    [Fact]
    public async Task Concurrent_activity_flood_has_no_tick_rows_or_late_updates()
    {
        await Setup();
        var baseline = await Dispatch("legacy", (_, _) => Task.CompletedTask);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var other = Dispatch("other", async (marker, snapshot) =>
        {
            if (marker != "live") return;
            ready.SetResult();
            await release.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(new PiActivitySnapshot("backoff", Clock.Start, null, null, RetryAttempt: 2), snapshot);
        });
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(baseline, await Dispatch("flood", (marker, snapshot) =>
            {
                if (marker == "live")
                {
                    Assert.Equal(new PiActivitySnapshot("streaming", Clock.Start, Clock.Start, Clock.Start), snapshot);
                    clock.Seconds = 1;
                }
                return Task.CompletedTask;
            }));
        }
        finally { release.TrySetResult(); await other; }
        Assert.Equal(3, (await store!.ListExecutionsAsync(runId)).Count);
    }

    [Fact]
    public async Task Production_dashboard_query_returns_only_safe_current_execution_activity()
    {
        await Setup(7);
        var runs = store!;
        var otherRunId = (await runs.AddRunAsync("text", "fixture", PbiSnapshot.Create("other"), agentBackend: AgentBackends.Pi)).Id;
        await runs.SetRunStateAsync(runId, RunState.Running);
        await runs.SetRunStateAsync(otherRunId, RunState.Running);
        await using var hub = await HubHost.StartAsync();
        using var link = new DashboardLink(hub.Url, runs, TimeSpan.FromMilliseconds(50))
        {
            PiActivities = slots,
            Config = config with { Pi = config.Pi! with { ProviderSilenceWarningSeconds = 12 } }
        };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (hub.Store.FactoryConnected) connected.TrySetResult();
        }
        hub.Store.Changed += OnChanged;
        try
        {
            await link.StartAsync(deadline.Token);
            await connected.Task.WaitAsync(deadline.Token);

            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var targetReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var otherReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task HoldAtLiveMarker(string marker, TaskCompletionSource ready)
            {
                if (marker != "live") return Task.CompletedTask;
                ready.SetResult();
                return release.Task;
            }
            async Task AwaitLiveAsync(Task ready, Task dispatch)
            {
                // Report setup/protocol failures directly rather than timing out waiting for a marker.
                if (await Task.WhenAny(ready, dispatch).WaitAsync(deadline.Token) == dispatch)
                {
                    await dispatch;
                    Assert.Fail("Dispatch ended before its live observation could be read.");
                }
            }

            var target = Dispatch("privacy", (marker, _) => HoldAtLiveMarker(marker, targetReady));
            var other = Dispatch(otherRunId, "other", (marker, _) => HoldAtLiveMarker(marker, otherReady));
            try
            {
                await AwaitLiveAsync(targetReady.Task, target);
                await AwaitLiveAsync(otherReady.Task, other);
                var executionId = Assert.Single(await runs.ListExecutionsAsync(runId)).Id;
                var otherExecutionId = Assert.Single(await runs.ListExecutionsAsync(otherRunId)).Id;
                Assert.NotEqual(9999L, executionId);

                // Read the actual SignalR completion before DTO binding can discard extra fields.
                var raw = await hub.InvokeQueryAsync<JsonElement>(HubContract.GetExecutionActivity,
                    new ExecutionActivityQuery(runId, executionId), deadline.Token);
                Assert.Equal(JsonValueKind.Object, raw.ValueKind);
                Assert.DoesNotContain("sentinel", raw.GetRawText(), StringComparison.Ordinal);
                Assert.Equal(new[] { "activeTools", "executionId", "heartbeatIntervalSeconds", "lastHeartbeatAt", "lastProgressAt",
                        "observedAt", "phase", "phaseStartedAt", "providerSilenceWarningSeconds", "retryAttempt", "runId" },
                    raw.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
                Assert.Equal(runId, raw.GetProperty("runId").GetInt64());
                Assert.Equal(executionId, raw.GetProperty("executionId").GetInt64());
                Assert.Equal("tools", raw.GetProperty("phase").GetString());
                Assert.Equal(Clock.Start, raw.GetProperty("phaseStartedAt").GetDateTimeOffset());
                Assert.Equal(Clock.Start, raw.GetProperty("observedAt").GetDateTimeOffset());
                Assert.Equal(7, raw.GetProperty("heartbeatIntervalSeconds").GetInt32());
                Assert.Equal(12, raw.GetProperty("providerSilenceWarningSeconds").GetInt32());
                Assert.Equal("workspace_read", Assert.Single(raw.GetProperty("activeTools").EnumerateArray()).GetString());
                foreach (var unknown in new[] { "lastHeartbeatAt", "lastProgressAt", "retryAttempt" })
                    Assert.Equal(JsonValueKind.Null, raw.GetProperty(unknown).ValueKind);

                var reply = await hub.Store.GetExecutionActivityAsync(runId, executionId, deadline.Token);
                Assert.NotNull(reply);
                Assert.Equal(runId, reply.RunId);
                Assert.Equal(executionId, reply.ExecutionId);
                Assert.Equal("tools", reply.Phase);
                Assert.Equal(["workspace_read"], reply.ActiveTools);
                var otherReply = await hub.Store.GetExecutionActivityAsync(otherRunId, otherExecutionId, deadline.Token);
                Assert.NotNull(otherReply);
                Assert.Equal("backoff", otherReply.Phase);
                Assert.Equal(2, otherReply.RetryAttempt);
                // Bypass the store's reply guard here so only the factory's membership check can reject it.
                Assert.Null(await hub.InvokeQueryAsync<ExecutionActivityDto?>(HubContract.GetExecutionActivity,
                    new ExecutionActivityQuery(otherRunId, executionId), deadline.Token));

                using var ui = new BunitContext();
                ui.JSInterop.Mode = JSRuntimeMode.Loose;
                ui.Services.AddFactoryHub();
                ui.Services.AddSingleton(hub.Store);
                ui.Services.GetRequiredService<NavigationManager>().NavigateTo($"/runs/{runId}?execution={executionId}");
                var page = ui.Render<RunDetail>(p => p.Add(c => c.Id, runId));
                const string outputToggle = ".output-toggle[aria-controls='run-agent-output']";
                page.WaitForAssertion(() =>
                {
                    Assert.Equal("true", page.Find($"#execution-{executionId}").GetAttribute("aria-current"));
                    Assert.Equal("false", page.Find(outputToggle).GetAttribute("aria-expanded"));
                    Assert.DoesNotContain("sentinel", page.Markup, StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(8));
                page.Find("[data-detail-section='executions'] .detail-section-toggle").Click();
                page.WaitForAssertion(() =>
                {
                    var row = page.Find($"#execution-{executionId}");
                    Assert.Equal("Tools", row.QuerySelector(".activity-phase")!.TextContent);
                    Assert.Equal("1", row.QuerySelector(".activity-tools")!.TextContent);
                    Assert.Equal("Unknown", row.QuerySelector(".worker-liveness")!.TextContent);
                    Assert.DoesNotContain("sentinel", page.Markup, StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(8));
                page.Find(outputToggle).Click();
                page.WaitForAssertion(() =>
                {
                    Assert.Equal("true", page.Find(outputToggle).GetAttribute("aria-expanded"));
                    Assert.Contains("filtered", page.FindAll("#run-agent-output:not([hidden]) .output-log .line .text")
                        .Select(line => line.TextContent));
                    Assert.DoesNotContain("sentinel", page.Markup, StringComparison.Ordinal);
                }, TimeSpan.FromSeconds(8));
            }
            finally
            {
                release.TrySetResult();
                await Task.WhenAll(target, other);
            }
        }
        finally
        {
            hub.Store.Changed -= OnChanged;
            await link.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Activity_metadata_cannot_publish_private_fields()
    {
        await Setup();
        Assert.Equal(["15", "filtered", "live"], await Dispatch("privacy", (marker, snapshot) =>
        {
            Assert.DoesNotContain("sentinel", JsonSerializer.Serialize(snapshot));
            if (marker == "filtered") Assert.Equal(new PiActivitySnapshot(null, null, null, null), snapshot);
            if (marker == "live") Assert.Equal(["workspace_read"], snapshot.ActiveTools);
            return Task.CompletedTask;
        }));
    }

    public async ValueTask DisposeAsync()
    {
        if (store is not null) await store.DisposeAsync();
        Directory.Delete(root, true);
    }
}
