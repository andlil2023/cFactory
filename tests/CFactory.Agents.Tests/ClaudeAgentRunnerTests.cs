using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Agents.Tests;

public class ClaudeAgentRunnerTests
{
    private static readonly string FakeClaudePath = LocateFakeClaude();

    private static string LocateFakeClaude()
    {
        var tfmDir = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = tfmDir.Parent!.Name;
        var exeName = OperatingSystem.IsWindows() ? "FakeClaude.exe" : "FakeClaude";
        for (var dir = tfmDir; dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "FakeClaude", "bin", configuration, tfmDir.Name, exeName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("FakeClaude executable not found; build tests/FakeClaude first.");
    }

    private static AgentRequest Request(string prompt = "hello") =>
        new("developer", "sonnet", prompt, Path.GetTempPath());

    private static async Task<(AgentResult Result, List<AgentOutput> Output)> RunAsync(
        string mode, string prompt = "hello", string? claudePath = null)
    {
        var runner = new ClaudeAgentRunner(claudePath ?? FakeClaudePath, [mode]);
        var output = new List<AgentOutput>();
        var result = await runner.RunAsync(Request(prompt), o => { output.Add(o); return Task.CompletedTask; }, CancellationToken.None);
        return (result, output);
    }

    [Fact]
    public async Task Prompt_is_passed_on_stdin_intact()
    {
        var prompt = string.Concat(Enumerable.Repeat("say \"hi\" 100% & <b>Åäö</b>\r\nline two\n", 1500));
        Assert.True(prompt.Length > 50_000);

        var (result, output) = await RunAsync("echo-stdin", prompt);

        Assert.True(result.Success, result.Error);
        var text = Assert.Single(output, o => o.Kind == "text");
        Assert.Equal(prompt, text.Text);
        Assert.Equal(3, result.InputTokens);
        Assert.Equal(5, result.OutputTokens);
    }

    [Fact]
    public async Task Arguments_include_model_and_stream_flags()
    {
        var (result, output) = await RunAsync("print-args");

        Assert.True(result.Success, result.Error);
        var args = Assert.Single(output, o => o.Kind == "text").Text.Split(' ');
        Assert.Contains("-p", args);
        Assert.Contains("--output-format", args);
        Assert.Contains("stream-json", args);
        Assert.Contains("--verbose", args);
        Assert.Contains("--model", args);
        Assert.Contains("sonnet", args);
    }

    [Fact]
    public async Task Nonzero_exit_without_result_is_failure()
    {
        var (result, _) = await RunAsync("fail");

        Assert.False(result.Success);
        Assert.Contains("fake claude exploded", result.Error);
        Assert.Contains("1", result.Error);
    }

    [Fact]
    public async Task Missing_executable_is_failure()
    {
        var (result, _) = await RunAsync("echo-stdin", claudePath: "no-such-claude");

        Assert.False(result.Success);
        Assert.Contains("not found", result.Error);
    }

    [Fact]
    public async Task Cancellation_kills_process_tree()
    {
        var runner = new ClaudeAgentRunner(FakeClaudePath, ["hang"]);
        using var cts = new CancellationTokenSource();
        var pids = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int[]? seen = null;
        Task<AgentResult>? run = null;
        try
        {
            run = runner.RunAsync(Request(), o =>
            {
                var parts = o.Text.Split(' ');
                if (parts.Length == 3 && parts[0] == "pids")
                    pids.TrySetResult([int.Parse(parts[1]), int.Parse(parts[2])]);
                return Task.CompletedTask;
            }, cts.Token);

            seen = await pids.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5)));

            foreach (var pid in seen)
                Assert.False(IsAlive(pid), $"process {pid} still alive");
        }
        finally
        {
            cts.Cancel();
            if (run is not null)
            {
                try { await run.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception) { /* cancelled, or already failed; cleanup only */ }
            }
            if (seen is not null)
                foreach (var pid in seen) KillIfAlive(pid);
        }
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static void KillIfAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
    }
}
