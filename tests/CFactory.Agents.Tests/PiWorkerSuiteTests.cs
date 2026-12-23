using System.Text.Json;
using CFactory.Core;
using CFactory.Core.TestImpact;
using CFactory.Core.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit.Abstractions;

namespace CFactory.Agents.Tests;

public sealed class PiWorkerSuiteTests(PiWorkerSuiteTests.SuiteFixture fixture) : IClassFixture<PiWorkerSuiteTests.SuiteFixture>
{
    [Fact]
    public void Worker_only_diff_with_requested_bridge_selects_real_suite_methods_directly()
    {
        const string fixturePath = "tests/CFactory.Agents.Tests/PiWorkerSuiteTests.cs";
        var root = Path.GetFullPath(Path.Combine(PiWorkerGate.CandidateSource(), "..", "..", ".."));
        var assembly = typeof(PiWorkerSuiteTests).Assembly;
        using var image = File.OpenRead(assembly.Location);
        var map = ReferenceMapReader.Read([new AssemblyImage(assembly.GetName().Name!, image, true)]);
        var request = new SelectionRequest(new ChangeSet([], ["src/CFactory.Agents/pi-worker/events.mjs"]),
            ["src/CFactory.Agents/CFactory.Agents.csproj", "tests/CFactory.Agents.Tests/CFactory.Agents.Tests.csproj"],
            [fixturePath], path => File.ReadAllText(Path.Combine(root, path)), []);
        var direct = TestSelector.Select(map, request).Direct.Select(test => test.FullyQualifiedName);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Candidate_Node_case_has_a_named_observed_result)}", direct);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Candidate_suite_is_complete_and_staged_in_a_private_directory)}", direct);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Real_worker_and_host_hold_quick_check_without_request_watchdog)}", direct);
        Assert.Contains($"{typeof(PiWorkerSuiteTests).FullName}.{nameof(Scheduler_pauses_and_resumes_with_independent_real_worker_watchdogs)}", direct);
        Assert.Empty(TestSelector.Select(map, request with { FixtureFiles = [] }).Direct);
    }

    public static IEnumerable<object[]> Node_cases => PiWorkerGate.RequiredCases.Select(name => new object[]
    {
        new NodeCase(name, OperatingSystem.IsWindows() && PiWorkerGate.WindowsExclusions.ContainsKey(name))
    });

    [Theory]
    [MemberData(nameof(Node_cases))]
    public async Task Candidate_Node_case_has_a_named_observed_result(NodeCase nodeCase) =>
        AssertObservedCase(await fixture.Run.Value, nodeCase);

    [Fact]
    public async Task Candidate_suite_is_complete_and_staged_in_a_private_directory()
    {
        var result = await fixture.Run.Value;
        Assert.True(result.Report.Errors.Count == 0, string.Join(Environment.NewLine, result.Report.Errors));
        Assert.True(result.BridgeError is null, result.BridgeError);
        Assert.Equal(PiWorkerGate.RequiredCases.Count, result.Report.Cases.Count);
        Assert.False(Directory.Exists(result.Stage), "The private worker installation must be deleted before results are published.");
    }

    [Fact]
    public async Task Real_worker_and_host_hold_quick_check_without_request_watchdog()
    {
        var result = await fixture.Run.Value;
        Assert.True(result.Report.Errors.Count == 0, string.Join(Environment.NewLine, result.Report.Errors));
        Assert.True(result.BridgeError is null, result.BridgeError);
    }

    [Fact]
    public async Task Scheduler_pauses_and_resumes_with_independent_real_worker_watchdogs()
    {
        var result = await fixture.Run.Value;
        Assert.True(result.Report.Errors.Count == 0, string.Join(Environment.NewLine, result.Report.Errors));
        Assert.True(result.PauseBridgeError is null, result.PauseBridgeError);
    }

    internal static void AssertObservedCase(SuiteResult result, NodeCase nodeCase)
    {
        var matching = result.Report.Cases.Where(item => item.Name == nodeCase.Name).ToArray();
        Assert.True(matching.Length == 1, $"Expected one observed Node result for '{nodeCase.Name}', found {matching.Length}. " +
            (result.Report.Cases.Count == 0 ? string.Join(Environment.NewLine, result.Report.Errors.Take(2)) : "Check the suite inventory result."));
        var row = matching[0];
        var expected = nodeCase.WindowsExclusion ? "skipped" : "passed";
        Assert.True(row.Status == expected, $"Node case '{row.Name}' was {row.Status}; expected {expected}. {row.Detail}");
    }

    public sealed class SuiteFixture
    {
        internal Lazy<Task<SuiteResult>> Run { get; } = new(() =>
            PiWorkerGate.InStagedWorker(PiWorkerGate.CandidateSource(), RunInStage));

        private static async Task<SuiteResult> RunInStage(string stage)
        {
            var prerequisites = await PiWorkerGate.CheckPrerequisites(stage);
            if (prerequisites.Count != 0) return new(stage, new([], prerequisites));
            var cache = PiWorkerGate.CacheDirectory();
            var install = await PiWorkerGate.RunOfflineInstall(stage, cache);
            var errors = PiWorkerGate.ValidateOfflineInstall(install);
            if (errors.Count != 0) return new(stage, new([], [..errors, $"npm cache used: {cache}"]));
            var report = await PiWorkerGate.RunCandidateTests(stage, OperatingSystem.IsWindows());
            if (report.Errors.Count != 0) return new(stage, report, "Node suite failed before bridge test.");
            try { await RunBridge(stage); }
            catch (Exception ex) { return new(stage, report, ex.ToString(), "Quick-check bridge failed before pause bridge."); }
            try { await RunPauseBridge(stage); return new(stage, report); }
            catch (Exception ex) { return new(stage, report, PauseBridgeError: ex.ToString()); }
        }

        private static async Task RunPauseBridge(string stage)
        {
            var state = Path.Combine(stage, "bridge-state");
            var worker = Path.Combine(state, "pi", "worker");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "PiWorkerPausePreload.mjs"), Path.Combine(worker, "bridge-preload.mjs"), true);
            var store = new InMemoryRunStore();
            var workspaces = new FakeWorkspaceProvider();
            var notifier = new RecordingNotifier();
            var time = new FakeTimeProvider(new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var config = new FactoryConfig { AgentBackend = AgentBackends.Pi, Pi = new PiConfig { DefaultModel = "gpt-4.1" } };
            var pipelines = new PipelineSelector(store, workspaces, config, Path.Combine(stage, "worktrees"),
                new FakeCommandRunner(), new RulesLocation(Path.Combine(stage, "rules"), false));
            var scheduler = new RunScheduler(store, new PiAgentRunner(PiWorkerGate.NodeExecutable, state), pipelines,
                workspaces, config, notifier, Path.Combine(stage, "scheduler-work"), timeProvider: time);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var loop = scheduler.RunLoopAsync(timeout.Token);
            long? runId = null;
            var waitingFor = "submission";
            try
            {
                var run = await scheduler.SubmitAsync("text", "pause bridge", "synthetic request");
                runId = run.Id;
                waitingFor = "paused state";
                await notifier.WaitForRunStateAsync(run.Id, RunState.Paused).WaitAsync(timeout.Token);
                var first = await ReadObservation("pause-first.json");
                Assert.Equal("exited", first.GetProperty("phase").GetString());
                Assert.Equal("completed", first.GetProperty("state").GetString());
                Assert.True(first.GetProperty("callbacks").GetInt32() > 0);
                Assert.Equal(0, first.GetProperty("timers").GetInt32());
                Assert.Equal(first.GetProperty("callbacks").GetInt32(), first.GetProperty("fired").GetInt32());
                Assert.False(first.GetProperty("aborted").GetBoolean());
                Assert.Equal(ExecutionState.Limited, Assert.Single(await store.ListExecutionsAsync(run.Id)).State);

                await scheduler.ResumeAsync(run.Id);
                var second = await ReadObservation("pause-second-active.json");
                Assert.Equal("active", second.GetProperty("phase").GetString());
                Assert.NotEqual(first.GetProperty("pid").GetInt32(), second.GetProperty("pid").GetInt32());
                Assert.Equal("active", second.GetProperty("state").GetString());
                Assert.Equal(1, second.GetProperty("timers").GetInt32());
                Assert.False(second.GetProperty("aborted").GetBoolean());
                // On Windows this denies replacement of the active snapshot while the next phase is published.
                await using var heldActiveObservation = new FileStream(Path.Combine(worker, "pause-second-active.json"),
                    FileMode.Open, FileAccess.Read, FileShare.Read);
                await File.WriteAllTextAsync(Path.Combine(worker, "pause-probe"), "probe", timeout.Token);
                second = await ReadObservation("pause-second-before-deadline.json");
                Assert.Equal("before-deadline", second.GetProperty("phase").GetString());
                Assert.Equal(99, second.GetProperty("now").GetInt32());
                Assert.Equal(1, second.GetProperty("timers").GetInt32());
                Assert.False(second.GetProperty("aborted").GetBoolean());
                await File.WriteAllTextAsync(Path.Combine(worker, "pause-advance"), "advance", timeout.Token);
                waitingFor = "failed state after advancing deadline";
                await notifier.WaitForRunStateAsync(run.Id, RunState.Failed).WaitAsync(timeout.Token);
                second = await ReadObservation("pause-second-exited.json");
                Assert.Equal("exited", second.GetProperty("phase").GetString());
                Assert.Equal("timed-out", second.GetProperty("state").GetString());
                Assert.Equal(1, second.GetProperty("fired").GetInt32());
                Assert.Equal(0, second.GetProperty("timers").GetInt32());
                Assert.True(second.GetProperty("aborted").GetBoolean());
                var executions = await store.ListExecutionsAsync(run.Id);
                Assert.Equal(new[] { ExecutionState.Limited, ExecutionState.Failed }, executions.Select(e => e.State));
            }
            catch (Exception ex)
            {
                var files = Directory.GetFiles(worker, "pause-*").Select(Path.GetFileName);
                var runs = notifier.Runs.Where(r => r.Id == runId).Select(r => $"{r.State} ({r.FailureReason})");
                var executions = runId is null ? [] : await store.ListExecutionsAsync(runId.Value);
                throw new InvalidOperationException($"Pause bridge failed waiting for {waitingFor}. " +
                    $"Files: {string.Join(", ", files)}; run states: {string.Join(", ", runs)}; " +
                    $"executions: {string.Join(", ", executions.Select(e => e.ToString()))}; " +
                    $"outputs: {string.Join("; ", notifier.Outputs.Where(o => o.RunId == runId).Select(o => o.Output.ToString()))}; " +
                    $"scheduler loop: {loop.Status}.", ex);
            }
            finally { await timeout.CancelAsync(); try { await loop; } catch (OperationCanceledException) { } }

            async Task<JsonElement> ReadObservation(string name)
            {
                waitingFor = name;
                var path = Path.Combine(worker, name);
                while (!File.Exists(path))
                {
                    if (loop.IsCompleted) throw new InvalidOperationException($"Scheduler loop stopped: {loop.Status}.", loop.Exception);
                    var latest = notifier.Runs.LastOrDefault(r => r.Id == runId);
                    if (latest?.State == RunState.Failed && name != "pause-second-exited.json")
                        throw new InvalidOperationException($"Run failed before {name}: {latest.FailureReason}");
                    await Task.Delay(10, timeout.Token);
                }
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, timeout.Token));
                return document.RootElement.Clone();
            }
        }

        private static async Task RunBridge(string stage)
        {
            var state = Path.Combine(stage, "bridge-state");
            var worktree = Directory.CreateDirectory(Path.Combine(stage, "bridge-worktree")).FullName;
            var worker = Directory.CreateDirectory(Path.Combine(state, "pi", "worker")).FullName;
            var agent = Directory.CreateDirectory(Path.Combine(state, "pi", "agent")).FullName;
            foreach (var file in Directory.GetFiles(stage, "*.mjs")) File.Copy(file, Path.Combine(worker, Path.GetFileName(file)));
            Directory.Move(Path.Combine(stage, "node_modules"), Path.Combine(worker, "node_modules"));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "PiWorkerBridgePreload.mjs"), Path.Combine(worker, "bridge-preload.mjs"));
            var workerPath = Path.Combine(worker, "worker.mjs");
            await File.WriteAllTextAsync(workerPath, "import './bridge-preload.mjs';\n" + await File.ReadAllTextAsync(workerPath));
            var sessionPath = Path.Combine(worker, "session.mjs");
            var session = await File.ReadAllTextAsync(sessionPath);
            const string seam = "    return session;";
            Assert.Equal(1, session.Split(seam).Length - 1);
            await File.WriteAllTextAsync(sessionPath, session.Replace(seam, "    globalThis.__bridgeAttach(session);\n" + seam));
            await File.WriteAllTextAsync(Path.Combine(agent, "auth.json"), JsonSerializer.Serialize(new {
                openai = new { type = "oauth", access = "synthetic-access", refresh = "synthetic-refresh", expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 3600000 }
            }));
            var commands = new HeldQuickCheckCommand();
            var workspace = new Workspace(worktree, worktree, "bridge", "", "");
            var checks = new PiQuickChecks(new Dictionary<string, PiQuickCheck> {
                ["unit"] = new("tests/Bridge.csproj", "test", "FullyQualifiedName~Bridge.Test")
            }, new BridgeWorkspaceProvider(), commands);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var runner = new PiAgentRunner(PiWorkerGate.NodeExecutable, state);
            var request = new AgentRequest("implement", "gpt-4.1", "Run the unit check", worktree, ToolProfile.WorktreeEdit) {
                QuickCheckNames = checks.Names, RunQuickCheck = checks.Bind(workspace)
            };
            var run = runner.RunAsync(request, _ => Task.CompletedTask, timeout.Token);
            try
            {
                var first = await Task.WhenAny(commands.Entered.Task, run).WaitAsync(timeout.Token);
                if (first == run) throw new InvalidOperationException($"Worker stopped before quick check command: {await run}");
                var command = await commands.Entered.Task;
                Assert.Equal("dotnet", command.FileName);
                Assert.Equal(new[] { "test", "./tests/Bridge.csproj", "--nologo", "--disable-build-servers", "--filter", "FullyQualifiedName~Bridge.Test" }, command.Args);
                Assert.Equal(worktree, command.WorkingDirectory);
                Assert.True(command.RequireDirectExecutable);
                var observation = Path.Combine(worker, "bridge-observation.json");
                await File.WriteAllTextAsync(Path.Combine(worker, "bridge-advance-clock"), "advance", timeout.Token);
                while (!File.Exists(observation))
                {
                    if (run.IsCompleted) throw new InvalidOperationException($"Worker stopped before clock observation: {await run}");
                    await Task.Delay(10, timeout.Token);
                }
                Assert.False(commands.Release.Task.IsCompleted, "The host quick-check command must still be active when the clock is advanced.");
                using (var held = JsonDocument.Parse(await File.ReadAllTextAsync(observation, timeout.Token)))
                {
                    var root = held.RootElement;
                    Assert.Equal("held", root.GetProperty("phase").GetString());
                    Assert.Equal(1000, root.GetProperty("now").GetInt32());
                    Assert.Equal(0, root.GetProperty("timers").GetInt32());
                    Assert.True(root.GetProperty("callbacks").GetInt32() > 0, "A watchdog must have been armed before tool execution.");
                    Assert.Equal(root.GetProperty("callbacks").GetInt32(), root.GetProperty("fired").GetInt32());
                    Assert.Equal("completed", root.GetProperty("states")[0].GetString());
                    Assert.False(root.GetProperty("aborted")[0].GetBoolean());
                    Assert.Equal(1, root.GetProperty("dispatches").GetInt32());
                }
                await Task.Delay(250, timeout.Token);
                Assert.False(run.IsCompleted, "Host callback must remain held beyond the synthetic request deadline.");
                using (var stillHeld = JsonDocument.Parse(await File.ReadAllTextAsync(observation, timeout.Token)))
                {
                    Assert.Equal("held", stillHeld.RootElement.GetProperty("phase").GetString());
                    Assert.Equal(0, stillHeld.RootElement.GetProperty("timers").GetInt32());
                    Assert.False(stillHeld.RootElement.GetProperty("aborted")[0].GetBoolean());
                }
                Assert.False(commands.Finished.Task.IsCompleted, "The host quick-check command must remain active until released.");
                commands.Release.TrySetResult();
                await commands.Finished.Task.WaitAsync(timeout.Token);
                var result = await run.WaitAsync(timeout.Token);
                Assert.True(result.Success, result.Error);
                Assert.Equal("done", result.FinalText);
                using var finished = JsonDocument.Parse(await File.ReadAllTextAsync(observation, timeout.Token));
                var final = finished.RootElement;
                Assert.Equal("finished", final.GetProperty("phase").GetString());
                Assert.Equal(0, final.GetProperty("timers").GetInt32());
                Assert.Equal(2, final.GetProperty("dispatches").GetInt32());
                Assert.Equal(2, final.GetProperty("states").GetArrayLength());
                Assert.Equal(2, final.GetProperty("aborted").GetArrayLength());
                Assert.All(final.GetProperty("states").EnumerateArray(), item => Assert.Equal("completed", item.GetString()));
                Assert.All(final.GetProperty("aborted").EnumerateArray(), item => Assert.False(item.GetBoolean()));
            }
            finally { commands.Release.TrySetResult(); await timeout.CancelAsync(); try { await run; } catch (OperationCanceledException) { } }
        }
    }

    private sealed class HeldQuickCheckCommand : ICommandRunner
    {
        public TaskCompletionSource<CommandRequest> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
        {
            Assert.True(Entered.TrySetResult(request), "Only one quick-check command is expected.");
            await Release.Task.WaitAsync(ct);
            Finished.TrySetResult();
            return new CommandResult(0, false, TimeSpan.Zero);
        }
    }

    private sealed class BridgeWorkspaceProvider : IWorkspaceProvider
    {
        public Task VerifyAsync(Workspace workspace, CancellationToken ct) => Task.CompletedTask;
        public Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> DiffAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task ResetAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
        public Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct) => throw new NotSupportedException();
    }

    internal sealed record SuiteResult(string Stage, PiWorkerGate.CandidateRun Report, string? BridgeError = null, string? PauseBridgeError = null);

    // xUnit abbreviates long string arguments. Serialize a case value so the test
    // identity can show the full Node name and label observed exclusions explicitly.
    public sealed class NodeCase : IXunitSerializable
    {
        public NodeCase() { }
        internal NodeCase(string name, bool windowsExclusion) => (Name, WindowsExclusion) = (name, windowsExclusion);
        internal string Name { get; private set; } = "";
        internal bool WindowsExclusion { get; private set; }
        public void Serialize(IXunitSerializationInfo info)
        {
            info.AddValue(nameof(Name), Name);
            info.AddValue(nameof(WindowsExclusion), WindowsExclusion);
        }
        public void Deserialize(IXunitSerializationInfo info)
        {
            Name = info.GetValue<string>(nameof(Name));
            WindowsExclusion = info.GetValue<bool>(nameof(WindowsExclusion));
        }
        public override string ToString() => WindowsExclusion ? $"Windows exclusion: {Name}" : Name;
    }
}
