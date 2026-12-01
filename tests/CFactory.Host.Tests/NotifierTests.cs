using CFactory.Core;
using Microsoft.Extensions.Hosting;

namespace CFactory.Host.Tests;

public class NotifierTests
{
    private sealed class RecordingNotifier : IRunNotifier
    {
        public List<string> Calls { get; } = [];
        /// <summary>A copy taken under the lock the writers hold: the factory keeps notifying while a test reads.</summary>
        public string[] Snapshot() { lock (Calls) return [.. Calls]; }
        public Task RunChangedAsync(Run run) { lock (Calls) Calls.Add("run"); return Task.CompletedTask; }
        public Task ExecutionChangedAsync(AgentExecution execution) { lock (Calls) Calls.Add("execution"); return Task.CompletedTask; }
        public Task OutputAppendedAsync(long runId, OutputEvent output) { lock (Calls) Calls.Add("output"); return Task.CompletedTask; }
    }

    private sealed class ThrowingNotifier : IRunNotifier
    {
        public Task RunChangedAsync(Run run) => throw new InvalidOperationException("boom run");
        public Task ExecutionChangedAsync(AgentExecution execution) => throw new InvalidOperationException("boom execution");
        public Task OutputAppendedAsync(long runId, OutputEvent output) => throw new InvalidOperationException("boom output");
    }

    private sealed class HostedNotifier : RecordingNotifierBase, IHostedService
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task StartAsync(CancellationToken cancellationToken) { Started.TrySetResult(); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private abstract class RecordingNotifierBase : IRunNotifier
    {
        private readonly RecordingNotifier _inner = new();
        public string[] Snapshot() => _inner.Snapshot();
        public Task RunChangedAsync(Run run) => _inner.RunChangedAsync(run);
        public Task ExecutionChangedAsync(AgentExecution execution) => _inner.ExecutionChangedAsync(execution);
        public Task OutputAppendedAsync(long runId, OutputEvent output) => _inner.OutputAppendedAsync(runId, output);
    }

    [Fact]
    public async Task Composite_failing_notifier_does_not_block_the_others_and_failure_is_reported()
    {
        var recording = new RecordingNotifier();
        var composite = new CompositeNotifier([new ThrowingNotifier(), recording]);
        var run = new Run(1, "text", "t", PbiSnapshot.Create("x"), RunState.Queued, null, DateTimeOffset.UtcNow, null, null);
        var execution = new AgentExecution(1, 1, "s", "r", "m", ExecutionState.Running, DateTimeOffset.UtcNow, null, 0, 0, null);
        var output = new OutputEvent(1, 1, DateTimeOffset.UtcNow, "text", "hi");

        var a = await Assert.ThrowsAsync<AggregateException>(() => composite.RunChangedAsync(run));
        Assert.IsType<InvalidOperationException>(Assert.Single(a.InnerExceptions));
        await Assert.ThrowsAsync<AggregateException>(() => composite.ExecutionChangedAsync(execution));
        await Assert.ThrowsAsync<AggregateException>(() => composite.OutputAppendedAsync(1, output));

        Assert.Equal(["run", "execution", "output"], recording.Calls);
    }

    [Fact]
    public async Task Hosted_service_notifier_is_started_and_receives_run_notifications()
    {
        var notifier = new HostedNotifier();
        var directory = Path.Combine(Path.GetTempPath(), "cfactory-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var store = new CFactory.Storage.SqliteRunStore(Path.Combine(directory, "factory.db"), TimeProvider.System);
        await store.InitializeAsync();
        var config = new FactoryConfig { ApiPort = TestPorts.Free(), DashboardPort = TestPorts.Free() };
        var app = FactoryApp.Build(config, store, new FakeAgentRunner(), new CFactory.Core.Tests.FakeWorkspaceProvider(),
            new CFactory.Core.Tests.FakeCommandRunner(), [notifier],
            Path.Combine(directory, "work"), directory);
        try
        {
            await app.StartAsync();
            await notifier.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.ApiPort}") };
            var response = await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(http, "/api/runs",
                new CFactory.Contracts.SubmitRequest("text", "t", "text"));
            response.EnsureSuccessStatusCode();
            var calls = await Poll.UntilAsync(() => Task.FromResult(notifier.Snapshot()), c => c.Contains("output"));
            Assert.Contains("run", calls);
            Assert.Contains("execution", calls);
            Assert.Contains("output", calls);
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            await store.DisposeAsync();
            try { Directory.Delete(directory, true); } catch (IOException) { }
        }
    }
}
