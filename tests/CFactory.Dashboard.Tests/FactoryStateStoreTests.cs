using CFactory.Contracts;
using CFactory.Dashboard;

namespace CFactory.Dashboard.Tests;

public class FactoryStateStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static RunDto Run(long id, string state, int minute = 0, bool finished = false) =>
        new(id, "text", $"run {id}", state, null, "sha", T0.AddMinutes(id), null,
            finished ? T0.AddMinutes(minute) : null, null, 0, 0);

    [Fact]
    public void Active_includes_ReviewFailed_runs()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Running"), Run(2, "ReviewFailed"), Run(3, "Succeeded", 5, true)]));

        Assert.Equal([1L, 2L], store.Active.Select(r => r.Id));
        Assert.Equal([3L], store.Finished.Select(r => r.Id));
    }

    [Fact]
    public void A_paused_run_is_listed_as_active()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Running"), Run(2, "Paused"), Run(3, "Queued")]));

        Assert.Equal([1L, 2L], store.Active.Select(r => r.Id));
        Assert.Equal([3L], store.Queue.Select(r => r.Id));
        Assert.Empty(store.Finished);
    }

    [Fact]
    public void A_blocked_run_is_listed_as_active()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Blocked"), Run(2, "Queued")]));

        Assert.Equal([1L], store.Active.Select(r => r.Id));
        Assert.Empty(store.Finished);
        Assert.Equal("state-blocked", RunFormat.StateClass("Blocked"));
    }

    [Fact]
    public void RunFormat_WaitsFor_names_the_dependencies_of_a_blocked_run()
    {
        var blocked = Run(1, "Blocked") with { BlockedOn = ["serverAPI", "other"] };

        Assert.Equal("waits for serverAPI, other", RunFormat.WaitsFor(blocked));
        Assert.Equal("", RunFormat.WaitsFor(Run(2, "Queued") with { BlockedOn = ["x"] }));
        Assert.Equal("", RunFormat.WaitsFor(Run(3, "Blocked")));
    }

    [Fact]
    public async Task UnblockRunAsync_invokes_UnblockRun_with_the_run_id_and_request()
    {
        var proxy = new RecordingProxy();
        var store = new FactoryStateStore(new FakeHub(proxy));
        store.SetConnected("c1", new FactoryStateDto("BOX", []));
        var request = new UnblockRequest("ready");

        var result = await store.UnblockRunAsync(7, request);

        Assert.True(result.Success);
        Assert.Equal(HubContract.UnblockRun, proxy.Method);
        Assert.Equal(7L, proxy.Args![0]);
        Assert.Same(request, proxy.Args[1]);
        Assert.False((await new FactoryStateStore().UnblockRunAsync(1, request)).Success);
    }

    [Fact]
    public void RunFormat_shows_paused_until_and_limited()
    {
        var at = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var paused = Run(1, "Paused") with { ResumeAt = at };

        Assert.Equal($"Paused until {at.ToLocalTime():yyyy-MM-dd HH:mm}", RunFormat.PausedUntil(paused));
        Assert.Equal("", RunFormat.PausedUntil(Run(2, "Running") with { ResumeAt = at }));
        Assert.Equal("", RunFormat.PausedUntil(paused with { ResumeAt = null }));
        Assert.Equal("state-paused", RunFormat.StateClass("Paused"));
        Assert.Equal("limited", RunFormat.ExecutionStateLabel("Limited"));
        Assert.Equal("Succeeded", RunFormat.ExecutionStateLabel("Succeeded"));
    }

    [Fact]
    public void Starts_disconnected_and_empty()
    {
        var store = new FactoryStateStore();

        Assert.False(store.FactoryConnected);
        Assert.Null(store.MachineName);
        Assert.Empty(store.Queue);
        Assert.Empty(store.Active);
        Assert.Empty(store.Finished);
    }

    [Fact]
    public void SetConnected_partitions_runs_into_three_lists_in_order()
    {
        var store = new FactoryStateStore();
        var state = new FactoryStateDto("BOX", [
            Run(1, "Succeeded", minute: 10, finished: true),
            Run(2, "Queued"),
            Run(3, "Running"),
            Run(4, "Failed", minute: 30, finished: true),
            Run(5, "Queued"),
            Run(6, "Stopped", minute: 20, finished: true),
        ]);

        store.SetConnected("c1", state);

        Assert.True(store.FactoryConnected);
        Assert.Equal("BOX", store.MachineName);
        Assert.Equal([2L, 5L], store.Queue.Select(r => r.Id));
        Assert.Equal([3L], store.Active.Select(r => r.Id));
        Assert.Equal([4L, 6L, 1L], store.Finished.Select(r => r.Id));
    }

    [Fact]
    public void A_run_that_needs_clarification_is_listed_as_finished()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "NeedsClarification", minute: 2, finished: true)]));

        Assert.Equal([1L], store.Finished.Select(r => r.Id));
    }

    [Fact]
    public void Apply_moves_run_between_lists_and_raises_Changed()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Queued")]));
        var changed = 0;
        store.Changed += () => changed++;

        store.Apply(Run(1, "Running"));
        Assert.Empty(store.Queue);
        Assert.Equal([1L], store.Active.Select(r => r.Id));

        store.Apply(Run(1, "Succeeded", minute: 5, finished: true));
        Assert.Empty(store.Active);
        Assert.Equal([1L], store.Finished.Select(r => r.Id));
        Assert.Equal(2, changed);
    }

    [Fact]
    public void Apply_unknown_run_adds_it()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", []));

        store.Apply(Run(7, "Queued"));

        Assert.Equal([7L], store.Queue.Select(r => r.Id));
    }

    [Fact]
    public void Append_raises_OutputAppended()
    {
        var store = new FactoryStateStore();
        (long, OutputEventDto)? seen = null;
        store.OutputAppended += (id, o) => seen = (id, o);
        var output = new OutputEventDto(3, 1, T0, "text", "hello");

        store.Append(9, output);

        Assert.Equal((9L, output), seen);
    }

    [Fact]
    public void SetDisconnected_keeps_last_runs_but_flags_disconnected()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Queued")]));
        var changed = 0;
        store.Changed += () => changed++;

        store.SetDisconnected("c1");

        Assert.False(store.FactoryConnected);
        Assert.Equal([1L], store.Queue.Select(r => r.Id));
        Assert.Equal(1, changed);
    }

    [Fact]
    public void A_second_connection_is_refused_while_the_first_is_open_and_changes_nothing()
    {
        var store = new FactoryStateStore();
        store.SetConnected("first", new FactoryStateDto("BOX", [Run(1, "Queued")]));
        var generation = store.ConnectionGeneration;
        var changed = 0;
        store.Changed += () => changed++;

        var accepted = store.SetConnected("second", new FactoryStateDto("OTHER", [Run(2, "Running")]));

        Assert.False(accepted);
        Assert.True(store.FactoryConnected);
        Assert.Equal("BOX", store.MachineName);
        Assert.Equal([1L], store.Queue.Select(r => r.Id));
        Assert.Empty(store.Active);
        Assert.Equal(generation, store.ConnectionGeneration);
        Assert.Equal(0, changed);
        Assert.True(store.IsCurrent("first"));
        Assert.False(store.IsCurrent("second"));
    }

    [Fact]
    public void The_current_connection_may_resend_its_full_state()
    {
        var store = new FactoryStateStore();
        store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Queued")]));

        Assert.True(store.SetConnected("c1", new FactoryStateDto("BOX", [Run(2, "Queued")])));

        Assert.Equal([2L], store.Queue.Select(r => r.Id));
    }

    [Fact]
    public void SetDisconnected_from_a_refused_connection_is_ignored()
    {
        var store = new FactoryStateStore();
        store.SetConnected("first", new FactoryStateDto("BOX", [Run(1, "Queued")]));
        store.SetConnected("second", new FactoryStateDto("BOX", []));

        store.SetDisconnected("second");

        Assert.True(store.FactoryConnected);
        Assert.Equal([1L], store.Queue.Select(r => r.Id));
    }

    [Fact]
    public void A_new_connection_is_accepted_once_the_old_one_has_disconnected()
    {
        var store = new FactoryStateStore();
        store.SetConnected("first", new FactoryStateDto("BOX", [Run(1, "Queued")]));
        store.SetDisconnected("first");

        Assert.True(store.SetConnected("second", new FactoryStateDto("BOX", [Run(2, "Queued")])));

        Assert.Equal([2L], store.Queue.Select(r => r.Id));
    }

    [Fact]
    public async Task GetRunDetail_returns_null_when_disconnected()
    {
        var store = new FactoryStateStore();

        Assert.Null(await store.GetRunDetailAsync(1));
    }

    [Fact]
    public async Task Actions_return_an_unsuccessful_result_when_disconnected()
    {
        var store = new FactoryStateStore();

        var results = new[]
        {
            await store.StopRunAsync(1), await store.ResumeRunAsync(1), await store.ProceedRunAsync(1),
            await store.CleanRunAsync(1), await store.OpenPullRequestAsync(1),
            await store.FixRunAsync(1, new FixRequest(["1:0"], "n", false)), await store.AcceptRunAsync(1, new AcceptRequest("n")),
            await store.RetryRunAsync(1, new RetryRequest("n")),
        };

        Assert.All(results, r =>
        {
            Assert.False(r.Success);
            Assert.Equal("Factory not connected.", r.Message);
            Assert.Null(r.PullRequestUrl);
        });
    }

    [Fact]
    public async Task RetryRunAsync_invokes_RetryRun_with_the_run_id_and_request()
    {
        var proxy = new RecordingProxy();
        var store = new FactoryStateStore(new FakeHub(proxy));
        store.SetConnected("c1", new FactoryStateDto("BOX", []));
        var request = new RetryRequest("try again");

        var result = await store.RetryRunAsync(7, request);

        Assert.True(result.Success);
        Assert.Equal(HubContract.RetryRun, proxy.Method);
        Assert.NotNull(proxy.Args);
        Assert.Equal(2, proxy.Args!.Length);
        Assert.Equal(7L, proxy.Args[0]);
        Assert.Same(request, proxy.Args[1]);
    }

    [Fact]
    public async Task Execution_activity_read_is_scoped_to_current_connection_and_requested_identity()
    {
        var expected = new ExecutionActivityDto(7, 9, "waiting", T0, null, null, null, null);
        var proxy = new RecordingProxy { Result = expected };
        var store = new FactoryStateStore(new FakeHub(proxy));
        var state = new FactoryStateDto("BOX", [Run(7, "Running")]);
        Assert.True(store.SetConnected("c1", state));

        var activity = await store.GetExecutionActivityAsync(7, 9);

        Assert.Equal(HubContract.GetExecutionActivity, proxy.Method);
        Assert.Equal(new ExecutionActivityQuery(7, 9), proxy.Args![0]);
        Assert.Equal(expected, activity);
        proxy.Result = expected with { RunId = 8 };
        Assert.Null(await store.GetExecutionActivityAsync(7, 9));
        proxy.Result = expected with { ExecutionId = 10 };
        Assert.Null(await store.GetExecutionActivityAsync(7, 9));
        proxy.Result = expected;

        async Task AssertObsoleteAsync(Action changeConnection)
        {
            var held = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
            proxy.PendingResult = held.Task;
            var read = store.GetExecutionActivityAsync(7, 9);
            try
            {
                Assert.False(read.IsCompleted);
                changeConnection();
            }
            finally { held.SetResult(expected); proxy.PendingResult = null; }
            Assert.Null(await read);
        }

        await AssertObsoleteAsync(() => Assert.True(store.SetConnected("c1", state))); // full-state resend
        await AssertObsoleteAsync(() =>
        {
            store.SetDisconnected("c1");
            Assert.True(store.SetConnected("c2", state)); // replacement reuses the same run and execution IDs
        });
        Assert.Equal(expected, await store.GetExecutionActivityAsync(7, 9));

        proxy.PendingResult = Task.FromException<object?>(new Microsoft.AspNetCore.SignalR.HubException("Client didn't provide a result."));
        Assert.Null(await store.GetExecutionActivityAsync(7, 9));
        proxy.PendingResult = null;
        store.SetDisconnected("c2");
        Assert.Null(await store.GetExecutionActivityAsync(7, 9));
    }

    internal sealed class RecordingProxy : Microsoft.AspNetCore.SignalR.ISingleClientProxy
    {
        public string? Method { get; private set; }
        public object?[]? Args { get; private set; }
        public object? Result { get; set; } = new RunActionResultDto(true, "ok");
        public Task<object?>? PendingResult { get; set; }
        public Func<object?[], CancellationToken, Task<object?>>? Read { get; set; }

        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            Method = method;
            Args = args;
            var value = Read is { } read ? await read(args, cancellationToken) :
                PendingResult is { } pending ? await pending.WaitAsync(cancellationToken) : Result;
            return (T)value!;
        }
    }

    internal sealed class FakeHub(RecordingProxy proxy) : Microsoft.AspNetCore.SignalR.IHubContext<FactoryHub>
    {
        public Microsoft.AspNetCore.SignalR.IHubClients Clients { get; } = new FakeClients(proxy);
        public Microsoft.AspNetCore.SignalR.IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class FakeClients(RecordingProxy proxy) : Microsoft.AspNetCore.SignalR.IHubClients
    {
        public Microsoft.AspNetCore.SignalR.IClientProxy All => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.ISingleClientProxy Client(string connectionId) => proxy;
        Microsoft.AspNetCore.SignalR.IClientProxy Microsoft.AspNetCore.SignalR.IHubClients<Microsoft.AspNetCore.SignalR.IClientProxy>.Client(string connectionId) => proxy;
        public Microsoft.AspNetCore.SignalR.IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Group(string groupName) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy User(string userId) => throw new NotSupportedException();
        public Microsoft.AspNetCore.SignalR.IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
    }

    [Fact]
    public void A_throwing_Changed_subscriber_does_not_starve_the_others_or_escape()
    {
        var store = new FactoryStateStore();
        var reached = 0;
        store.Changed += () => throw new ObjectDisposedException("component");
        store.Changed += () => reached++;

        store.SetConnected("c1", new FactoryStateDto("BOX", []));
        store.Apply(Run(1, "Queued"));
        store.SetDisconnected("c1");

        Assert.Equal(3, reached);
    }

    [Fact]
    public void A_throwing_OutputAppended_subscriber_does_not_starve_the_others_or_escape()
    {
        var store = new FactoryStateStore();
        var received = new List<long>();
        store.OutputAppended += (_, _) => throw new ObjectDisposedException("component");
        store.OutputAppended += (runId, _) => received.Add(runId);

        store.Append(7, new OutputEventDto(1, 0, T0, "text", "hi"));

        Assert.Equal([7L], received);
    }

    [Fact]
    public void ConnectionGeneration_increases_on_every_accepted_connection_and_not_on_disconnect()
    {
        var store = new FactoryStateStore();
        var start = store.ConnectionGeneration;

        store.SetConnected("c1", new FactoryStateDto("BOX", []));
        var first = store.ConnectionGeneration;
        store.SetDisconnected("c1");
        store.SetConnected("c2", new FactoryStateDto("BOX", [])); // reconnect
        var second = store.ConnectionGeneration;
        store.SetConnected("refused", new FactoryStateDto("BOX", [])); // refused: no change
        Assert.Equal(second, store.ConnectionGeneration);
        store.SetDisconnected("c2");
        var afterDisconnect = store.ConnectionGeneration;
        store.SetConnected("c3", new FactoryStateDto("BOX", []));

        Assert.True(first > start);
        Assert.True(second > first);
        Assert.Equal(second, afterDisconnect);
        Assert.True(store.ConnectionGeneration > afterDisconnect);
    }
}
