using System.Diagnostics;
using CFactory.Agents;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed class PiVerificationWorkerExitTests
{
    private sealed class NodeFactAttribute : FactAttribute
    {
        public NodeFactAttribute()
        {
            if (!Path.IsPathFullyQualified(ExecutableResolver.Resolve("node").FileName))
                Skip = "Node.js not found on PATH.";
        }
    }

    [NodeFact]
    public async Task Authoritative_verification_starts_only_after_Pi_worker_exits()
    {
        var root = Path.Combine(Path.GetTempPath(), "cf-pi-verify-exit-" + Guid.NewGuid().ToString("N"));
        var worker = Path.Combine(root, "pi", "worker");
        Directory.CreateDirectory(worker);
        var ready = Path.Combine(worker, "ready");
        var release = Path.Combine(worker, "release");
        var expired = Path.Combine(worker, "expired");
        await File.WriteAllTextAsync(Path.Combine(worker, "worker.mjs"), """
            import fs from 'node:fs';
            import { fileURLToPath } from 'node:url';
            import path from 'node:path';
            const dir = path.dirname(fileURLToPath(import.meta.url));
            await new Promise(resolve => process.stdin.once('data', resolve));
            console.log(JSON.stringify({type:'result', success:true, finalText:'done'}));
            fs.writeFileSync(path.join(dir, 'ready.tmp'), String(process.pid));
            fs.renameSync(path.join(dir, 'ready.tmp'), path.join(dir, 'ready'));
            while (!fs.existsSync(path.join(dir, 'release'))) await new Promise(r => setTimeout(r, 10));
            // This is a test-only timer, not the standalone or production request lifecycle.
            setTimeout(() => fs.writeFileSync(path.join(dir, 'expired'), 'expired'), 1000).unref();
            fs.writeFileSync(path.join(dir, 'armed'), 'armed');
            """);
        var repo = new RepoConfig
        {
            Path = Path.Combine(root, "repo"), Investigate = false, Review = false, SelfVerify = true,
            Verify = [new() { Name = "verify", Command = "check", Args = ["all"] }],
        };
        var config = new FactoryConfig
        {
            AgentBackend = AgentBackends.Pi, Pi = new() { DefaultModel = "gpt" },
            Repos = new() { ["r"] = repo }, MaxAttempts = 1,
        };
        var commands = new FakeCommandRunner().On("check all", new FakeCommand(0, Delay: TimeSpan.FromMilliseconds(1200)));
        var workspaces = new FakeWorkspaceProvider();
        var notifier = new RecordingNotifier();
        var store = new SqliteRunStore(Path.Combine(root, "runs.db"), TimeProvider.System);
        await store.InitializeAsync();
        var pipeline = new PipelineSelector(store, workspaces, config, Path.Combine(root, "trees"), commands,
            new RulesLocation(Path.Combine(root, "rules"), false));
        var scheduler = new RunScheduler(store, new PiAgentRunner("node", root), pipeline, workspaces, config, notifier, root);
        var run = await scheduler.SubmitAsync("text", "title", "Implement the change.", "r", repo.Path);
        using var stop = new CancellationTokenSource();
        var loop = scheduler.RunLoopAsync(stop.Token);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (!File.Exists(ready)) await Task.Delay(10, timeout.Token);
            var pid = int.Parse(await File.ReadAllTextAsync(ready, timeout.Token));
            using var process = Process.GetProcessById(pid);
            Assert.False(process.HasExited);
            Assert.Empty(commands.Requests);
            await File.WriteAllTextAsync(release, "go", timeout.Token);
            await commands.WaitForCallAsync(0);
            Assert.True(process.HasExited);
            Assert.True(File.Exists(Path.Combine(worker, "armed")));
            await notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
            Assert.Contains(await store.ListVerifyResultsAsync(run.Id), result => result.Name == "verify" && result.Passed);
            Assert.False(File.Exists(expired));
        }
        finally
        {
            stop.Cancel();
            await loop.WaitAsync(TimeSpan.FromSeconds(5));
            await store.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
