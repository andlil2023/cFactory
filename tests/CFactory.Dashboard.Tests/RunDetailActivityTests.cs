using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public sealed class RunDetailActivityTests : BunitContext
{
    private static readonly DateTimeOffset Start = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Clock _clock = new();
    private readonly FactoryStateStoreTests.RecordingProxy _proxy = new();
    private readonly FactoryStateStore _store;
    private readonly DetailSource _source = new();
    private readonly List<ExecutionActivityQuery> _reads = [];
    private Func<ExecutionActivityQuery, CancellationToken, Task<object?>> _reply = (_, _) => Task.FromResult<object?>(null);

    public RunDetailActivityTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        _store = new(new FactoryStateStoreTests.FakeHub(_proxy));
        _proxy.Read = (args, token) =>
        {
            if (args is not [ExecutionActivityQuery query]) return Task.FromResult<object?>(null);
            _reads.Add(query);
            return _reply(query, token);
        };
        Services.AddFactoryHub();
        Services.AddSingleton(_store);
        Services.AddSingleton<IRunDetailSource>(_source);
        Services.AddSingleton<TimeProvider>(_clock);
    }

    private static ExecutionDto Row(long id, long run = 7, string backend = "pi", string role = "agent", int? task = null) =>
        new(id, run, "implement", role, "model", "Running", Start, null, 0, 0, null, 1, task, backend);

    private void Publish(string connection, long run, string state, params ExecutionDto[] rows)
    {
        RunDto summary = new(run, "text", "fixture", state, null, "0123456789abcdef", Start, Start, null,
            "model", 0, 0, ExecutionCount: rows.Length, FinishedExecutionCount: rows.Count(e => e.FinishedAt is not null));
        _source.Detail = new(summary, "fixture", rows, []);
        Assert.True(_store.SetConnected(connection, new("fixture", [summary])));
    }

    private IRenderedComponent<RunDetail> Open(long id = 7)
    {
        var page = Render<RunDetail>(p => p.Add(c => c.Id, id));
        Expand(page);
        return page;
    }

    private static void Expand(IRenderedComponent<RunDetail> page) =>
        page.Find("[data-detail-section='executions'] .detail-section-toggle").Click();

    private static string Field(IRenderedComponent<RunDetail> page, long id, string field) =>
        page.Find($"#execution-{id} .{field}").TextContent.Trim();

    private static bool Warns(IRenderedComponent<RunDetail> page, long id) =>
        page.FindAll($"#execution-{id} .provider-silence").Count != 0;

    private async Task Tick(IRenderedComponent<RunDetail> page, int seconds = 1) =>
        await page.InvokeAsync(() => _clock.Advance(seconds));

    [Theory]
    [InlineData(12)]
    [InlineData(60)]
    public async Task Rows_render_confirmed_activity_with_independent_liveness_and_silence(int threshold)
    {
        var snapshot = new ExecutionActivityDto(7, 1, "tools", Start.AddHours(-25), null, null,
            ["workspace_search", "workspace_search"], 2, Start, 2, threshold);
        _reply = (query, _) => Task.FromResult<object?>(query.ExecutionId == 1
            ? snapshot with { ObservedAt = _clock.HostNow } : null);
        Publish("a", 7, "Running", Row(1), Row(2, task: 2), Row(3, backend: "claude-code"), Row(4, role: "factory"));
        var page = Open();
        Assert.Equal("Tools", Field(page, 1, "activity-phase"));
        Assert.Equal("25:00:00", Field(page, 1, "activity-elapsed"));
        Assert.Equal("2", Field(page, 1, "activity-tools"));
        Assert.Equal("2", Field(page, 1, "activity-retry"));
        Assert.Equal("Unknown", Field(page, 1, "worker-liveness"));
        Assert.False(Warns(page, 1));
        Assert.Equal("Unknown", Field(page, 2, "activity-phase"));
        Assert.Empty(page.FindAll("#execution-3 .execution-activity, #execution-4 .execution-activity"));
        Assert.Equal([1L, 2L], _reads.Select(q => q.ExecutionId));

        snapshot = snapshot with { Phase = "waiting", PhaseStartedAt = Start, ActiveTools = [], LastHeartbeatAt = Start };
        await Tick(page, 5);
        Assert.Equal("Waiting for provider", Field(page, 1, "activity-phase"));
        Assert.Equal("Responsive", Field(page, 1, "worker-liveness"));
        Assert.False(Warns(page, 1));
        await Tick(page);
        Assert.Equal("Stale", Field(page, 1, "worker-liveness"));
        await Tick(page, threshold - 7);
        Assert.False(Warns(page, 1));
        await Tick(page);
        Assert.True(Warns(page, 1));
        snapshot = snapshot with { LastHeartbeatAt = _clock.HostNow };
        await Tick(page);
        Assert.Equal("Responsive", Field(page, 1, "worker-liveness"));
        Assert.Equal("Unknown", Field(page, 1, "activity-progress"));
        Assert.True(Warns(page, 1));

        snapshot = snapshot with { Phase = "streaming", PhaseStartedAt = _clock.HostNow, LastProgressAt = _clock.HostNow };
        await Tick(page);
        Assert.Equal("Provider streaming", Field(page, 1, "activity-phase"));
        Assert.NotEqual("Unknown", Field(page, 1, "activity-progress"));
        Assert.False(Warns(page, 1));
        await Tick(page, threshold - 1);
        Assert.True(Warns(page, 1));
        _store.Append(7, new(1, 1, _clock.HostNow, "system", "verify private-command: private-command-line"));
        await Tick(page);
        page.WaitForAssertion(() =>
        {
            Assert.Equal("Factory verification", Field(page, 1, "activity-phase"));
            Assert.Equal("Unknown", Field(page, 2, "activity-phase"));
            Assert.False(Warns(page, 1));
            Assert.DoesNotContain("private-command", page.Find("#execution-1").TextContent);
        });
        _store.Append(7, new(1, 2, _clock.HostNow, "system", "verify private-command: passed in 0:01"));
        snapshot = snapshot with { Phase = "backoff" };
        await Tick(page);
        Assert.Equal("Retry backoff", Field(page, 1, "activity-phase"));
        Assert.False(Warns(page, 1));
        snapshot = snapshot with { Phase = null, PhaseStartedAt = null };
        await Tick(page);
        Assert.Equal("Unknown", Field(page, 1, "activity-phase"));
        Assert.False(Warns(page, 1));
        snapshot = snapshot with { Phase = "waiting", PhaseStartedAt = _clock.HostNow };
        await Tick(page);
        Assert.False(Warns(page, 1));
        await Tick(page, threshold - 1);
        Assert.True(Warns(page, 1));
        Assert.Equal(1, _source.Loads);
    }

    [Fact]
    public async Task Ended_rows_lose_reads_but_siblings_keep_timing_and_terminal_runs_stop_ticks()
    {
        var row = Row(1);
        var sibling = Row(2);
        var held = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken heldToken = default;
        _reply = (query, token) => Task.FromResult<object?>(Waiting(query));
        Publish("a", 7, "Running", row, sibling);
        var page = Open();
        Assert.True(Warns(page, 1));
        Assert.True(Warns(page, 2));
        _reply = (query, token) =>
        {
            if (query.ExecutionId != 1) return Task.FromResult<object?>(Waiting(query));
            heldToken = token;
            return held.Task.WaitAsync(token);
        };
        await Tick(page);
        var count = _reads.Count;
        await Tick(page, 3);
        Assert.Equal(count, _reads.Count);
        // A normal run update, not a resync: the sibling retains its existing sample.
        _source.Detail = _source.Detail with
        {
            Run = _source.Detail.Run with { FinishedExecutionCount = 1 },
            Executions = [row with { FinishedAt = _clock.HostNow, State = "Succeeded" }, sibling]
        };
        _store.Apply(_source.Detail.Run);
        page.WaitForAssertion(() =>
        {
            Assert.True(heldToken.IsCancellationRequested);
            Assert.Empty(page.FindAll("#execution-1 .execution-activity"));
            Assert.True(Warns(page, 2));
        });
        held.SetResult(Waiting(new(7, 1)));
        count = _reads.Count;
        await Tick(page);
        Assert.All(_reads.Skip(count), q => Assert.Equal(2, q.ExecutionId));
        Assert.True(_reads.Count > count);
        _store.Apply(_source.Detail.Run with { State = "Paused" });
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".provider-silence")));
        Assert.Equal(0, _clock.LiveTimers);
        await Tick(page, 20);
        Assert.Equal(0, _clock.LiveTimers);
        _store.Apply(_source.Detail.Run);
        page.WaitForAssertion(() => Assert.True(Warns(page, 2)));
        _store.Apply(_source.Detail.Run with { State = "Succeeded" });
        page.WaitForAssertion(() => Assert.Empty(page.FindAll(".provider-silence")));
        Assert.Equal(0, _clock.LiveTimers);
    }

    [Fact]
    public async Task Disconnect_resync_navigation_and_disposal_invalidate_pending_scopes()
    {
        _reply = (query, _) => Task.FromResult<object?>(Waiting(query));
        Publish("a", 7, "Running", Row(1));
        var page = Open();
        Assert.True(Warns(page, 1));
        var held = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken canceled = default;
        _reply = (_, token) => { canceled = token; return held.Task.WaitAsync(token); };
        await Tick(page);
        _store.SetDisconnected("a");
        page.WaitForAssertion(() =>
        {
            Assert.True(canceled.IsCancellationRequested);
            Assert.False(Warns(page, 1));
        });
        Assert.Equal(0, _clock.LiveTimers);
        _reply = (_, _) => Task.FromResult<object?>(null);
        Publish("b", 7, "Running", Row(1));
        held.SetResult(Waiting(new(7, 1)));
        await Tick(page);
        Assert.Equal("Unknown", Field(page, 1, "activity-phase"));
        Assert.False(Warns(page, 1));
        Publish("b", 8, "Running", Row(1, run: 8));
        _reply = (query, _) => Task.FromResult<object?>(Waiting(query));
        page.Render(p => p.Add(c => c.Id, 8));
        Expand(page);
        Assert.True(Warns(page, 1));
        Assert.Equal(new ExecutionActivityQuery(8, 1), _reads[^1]);
        var finalRead = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reply = (_, token) => { canceled = token; return finalRead.Task.WaitAsync(token); };
        await Tick(page);
        Assert.False(canceled.IsCancellationRequested);
        await DisposeComponentsAsync();
        Assert.True(canceled.IsCancellationRequested);
        Assert.Equal(0, _clock.LiveTimers);
    }

    private ExecutionActivityDto Waiting(ExecutionActivityQuery q) =>
        new(q.RunId, q.ExecutionId, "waiting", Start.AddMinutes(-2), null, Start, [], null, _clock.HostNow, 15, 60);

    private sealed class DetailSource : IRunDetailSource
    {
        public RunDetailDto Detail { get; set; } = null!;
        public int Loads { get; private set; }
        public Task<RunDetailDto?> GetRunDetailAsync(long runId)
        {
            Loads++;
            return Task.FromResult<RunDetailDto?>(Detail.Run.Id == runId ? Detail : null);
        }
    }

    private sealed class Clock : TimeProvider
    {
        private readonly List<TestTimer> _timers = [];
        private int _seconds;
        public DateTimeOffset HostNow => Start.AddSeconds(_seconds);
        public override DateTimeOffset GetUtcNow() => HostNow;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => TimeSpan.FromSeconds(_seconds).Ticks;
        public int LiveTimers => _timers.Count(t => !t.Disposed);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), dueTime);
            Assert.Equal(dueTime, period);
            var timer = new TestTimer(callback, state);
            _timers.Add(timer);
            return timer;
        }
        public void Advance(int seconds)
        {
            _seconds += seconds;
            foreach (var timer in _timers.ToArray()) timer.Fire();
        }
        private sealed class TestTimer(TimerCallback tick, object? state) : ITimer
        {
            public bool Disposed { get; private set; }
            public void Fire() { if (!Disposed) tick(state); }
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }
}
