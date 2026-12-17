using System.Text.Json;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;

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
                activity({signal:'phase',phase:'tools',tools:['workspace_read'],executionId:9999});
            }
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

    private async Task<string[]> Dispatch(string scenario, Func<string, PiActivitySnapshot, Task> inspect)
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
        var answer = await steps.RunExecutionAsync<string>(runId, null, scenario, "investigate", "fixture", 1,
            "header", [], null, async () =>
            {
                id = (await store!.ListExecutionsAsync(runId)).Single(e => e.Stage == scenario).Id;
                return new PreparedAgentRequest(new("investigate", "fixture", scenario, root));
            }, (_, result, _) => Task.FromResult((result.FinalText!, ExecutionState.Succeeded, (string?)null)), limit.Token);
        Assert.Equal("done", answer);
        Assert.NotNull(last);
        Assert.Same(last, captured!.Snapshot);
        Assert.Null(slots.GetSnapshot(id));
        var rows = await store!.ListOutputAsync(id);
        Assert.Equal(new[] { "header" }.Concat(observed), rows.Select(r => r.Text));
        Assert.DoesNotContain("sentinel", JsonSerializer.Serialize(new { rows, observed, last, executions = await store.ListExecutionsAsync(runId) }));
        return observed.ToArray();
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
