using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces;

namespace CFactory.Host.Tests;

/// <summary>Exercises the production stdout/stderr pumps with offline provider stand-ins.</summary>
public sealed class PullRequestSyncProcessTests
{
    private sealed class ScriptCli(string script) : ICommandRunner
    {
        public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
            new ProcessCommandRunner().RunAsync(request with
            {
                FileName = "powershell.exe",
                Args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script]
            }, onLine, ct);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Successful_provider_json_with_interleaved_stderr_is_saved(bool github)
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("cfactory-pr-cli-");
        try
        {
            var payload = PullRequestSyncTests.Payload(github, github ? "MERGED" : "completed", false, "2025-01-01T01:02:03Z");
            var script = Path.Combine(dir.FullName, "provider.ps1");
            // Split the object across lines, with stderr before, during and after the JSON.
            var split = payload.IndexOf(',') + 1;
            await File.WriteAllTextAsync(script,
                "[Console]::Error.WriteLine('WARNING SECRET before')\n" +
                $"[Console]::Out.WriteLine('{payload[..split]}')\n" +
                "[Console]::Error.WriteLine('WARNING SECRET during')\n" +
                $"[Console]::Out.WriteLine('{payload[split..]}')\n" +
                "[Console]::Error.WriteLine('WARNING SECRET after')\n");
            var store = new InMemoryRunStore();
            var run = await PullRequestSyncTests.Seed(store, github);
            var observed = (await new PullRequestSync(store, new ScriptCli(script)).SyncAsync(run.Id))!;
            Assert.Equal("merged", observed.PullRequestStatus);
            Assert.Equal(DateTimeOffset.Parse("2025-01-01T01:02:03Z"), observed.PullRequestMergedAt);
            Assert.NotNull(observed.PullRequestSyncedAt);
            Assert.Equal(observed, await store.GetRunAsync(run.Id));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Runner_keeps_existing_combined_output_by_default(bool stdoutOnly)
    {
        if (!OperatingSystem.IsWindows()) return;
        var lines = new List<string>();
        var result = await new ProcessCommandRunner().RunAsync(
            new CommandRequest("cmd.exe", ["/c", "echo stdout& echo diagnostic 1>&2"], AppContext.BaseDirectory,
                TimeSpan.FromSeconds(30), StandardOutputOnly: stdoutOnly),
            line => { lines.Add(line); return Task.CompletedTask; }, default);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains(lines, line => line.Trim() == "stdout");
        Assert.Equal(!stdoutOnly, lines.Any(line => line.Trim() == "diagnostic"));
    }
}
