using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Agents.Tests;

public class ClaudeAgentRunnerTests
{
    internal static readonly string FakeClaudePath = LocateFakeClaude();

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

    /// <summary>FakeClaude picks its mode from its arguments; the mode travels as the model name.</summary>
    private static AgentRequest Request(string mode, string prompt = "hello") =>
        new("developer", mode, prompt, Path.GetTempPath());

    private static async Task<(AgentResult Result, List<AgentOutput> Output)> RunAsync(
        string mode, string prompt = "hello", string? claudePath = null)
    {
        var runner = new ClaudeAgentRunner(claudePath ?? FakeClaudePath);
        var output = new List<AgentOutput>();
        var result = await runner.RunAsync(Request(mode, prompt), o => { output.Add(o); return Task.CompletedTask; }, CancellationToken.None);
        return (result, output);
    }

    [Fact]
    public async Task The_final_text_of_a_successful_run_reaches_the_caller()
    {
        var (result, _) = await RunAsync("echo-stdin");

        Assert.True(result.Success, result.Error);
        Assert.Equal("ok", result.FinalText);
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
    public async Task A_child_that_writes_a_lot_before_reading_stdin_does_not_deadlock()
    {
        var prompt = new string('p', 300_000);

        var run = RunAsync("flood-first", prompt);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(30)));

        Assert.Same(run, finished);
        var (result, output) = await run;
        Assert.True(result.Success, result.Error);
        Assert.Equal(201, output.Count(o => o.Kind == "text"));
        Assert.Contains(output, o => o.Text == "stdin-length 300000");
    }

    [Fact]
    public async Task Cancelling_during_a_blocked_prompt_write_waits_for_the_stdout_pump()
    {
        // The child never reads stdin, so the 5 MB prompt write blocks; it has already written one line, which
        // makes the pump call onOutput (slowly). Cancel while that call is in flight.
        var runner = new ClaudeAgentRunner(FakeClaudePath);
        using var cts = new CancellationTokenSource();
        var inFlight = 0;
        var calls = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = runner.RunAsync(Request("emit-no-read", new string('p', 5_000_000)), async _ =>
        {
            Interlocked.Increment(ref calls);
            Interlocked.Increment(ref inFlight);
            started.TrySetResult();
            await Task.Delay(400);
            Interlocked.Decrement(ref inFlight);
        }, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Equal(0, Volatile.Read(ref inFlight));
        var callsAtReturn = Volatile.Read(ref calls);
        await Task.Delay(300);
        Assert.Equal(callsAtReturn, Volatile.Read(ref calls));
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
        Assert.Equal("print-args", args[Array.IndexOf(args, "--model") + 1]);
    }

    [Fact]
    public void Arguments_follow_the_request_tool_profile()
    {
        var edit = ClaudeAgentRunner.BuildArguments(
            new AgentRequest("implement", "sonnet", "p", Path.GetTempPath(), ToolProfile.WorktreeEdit));
        var plain = ClaudeAgentRunner.BuildArguments(new AgentRequest("summarise", "haiku", "p", Path.GetTempPath()));

        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--model", "sonnet"], edit.Take(6));
        Assert.Equal(ClaudeArgs.WorktreeEdit, edit.Skip(6));
        Assert.Equal(["-p", "--output-format", "stream-json", "--verbose", "--model", "haiku"], plain.Take(6));
        Assert.Equal(ClaudeArgs.ReadOnlyIsolated, plain.Skip(6));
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
        var runner = new ClaudeAgentRunner(FakeClaudePath);
        using var cts = new CancellationTokenSource();
        var pids = new TaskCompletionSource<int[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        int[]? seen = null;
        Task<AgentResult>? run = null;
        try
        {
            run = runner.RunAsync(Request("hang"), o =>
            {
                var parts = o.Text.Split(' ');
                if (parts.Length == 3 && parts[0] == "pids")
                {
                    // Cancel before returning to the pump: killing the process can
                    // make EOF and process exit complete without throwing themselves.
                    cts.Cancel();
                    pids.TrySetResult([int.Parse(parts[1]), int.Parse(parts[2])]);
                }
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

[Collection("environment")]
public class ClaudeAgentRunnerEnvironmentTests
{
    [Fact]
    public async Task Api_credentials_are_removed_from_the_child_environment_and_other_variables_are_kept()
    {
        var names = new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL", "CFACTORY_TEST_KEEP" };
        var saved = names.ToDictionary(n => n, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("ANTHROPIC_API_KEY", "sk-secret");
            Environment.SetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN", "token-secret");
            Environment.SetEnvironmentVariable("ANTHROPIC_BASE_URL", "http://example.invalid");
            Environment.SetEnvironmentVariable("CFACTORY_TEST_KEEP", "yes");
            var runner = new ClaudeAgentRunner(ClaudeAgentRunnerTests.FakeClaudePath);
            var output = new List<AgentOutput>();

            var result = await runner.RunAsync(new AgentRequest("developer", "print-env", "hi", Path.GetTempPath()),
                o => { output.Add(o); return Task.CompletedTask; }, CancellationToken.None);

            Assert.True(result.Success, result.Error);
            var text = Assert.Single(output, o => o.Kind == "text").Text;
            Assert.DoesNotContain("ANTHROPIC_API_KEY", text);
            Assert.DoesNotContain("ANTHROPIC_AUTH_TOKEN", text);
            Assert.DoesNotContain("secret", text);
            Assert.Contains("CFACTORY_TEST_KEEP=yes", text);
            Assert.Contains("ANTHROPIC_BASE_URL=http://example.invalid", text); // only credentials are stripped
        }
        finally
        {
            foreach (var (name, value) in saved) Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static readonly string[] BashTimeoutVariables = ["BASH_DEFAULT_TIMEOUT_MS", "BASH_MAX_TIMEOUT_MS"];

    [Fact]
    public void Verify_profile_arguments_are_exactly_the_documented_list()
    {
        var request = new AgentRequest("implement", "sonnet", "p", Path.GetTempPath(), ToolProfile.WorktreeEditVerify,
            ["dotnet build -p:X=1", "dotnet test"], 30);

        var args = ClaudeAgentRunner.BuildArguments(request);

        Assert.Equal(
        [
            "-p", "--output-format", "stream-json", "--verbose", "--model", "sonnet",
            "--safe-mode", "--setting-sources", "", "--tools", "Read,Grep,Glob,Edit,Write,Bash",
            "--strict-mcp-config",
            "--allowedTools", "Bash(dotnet build -p:X=1:*)", "Bash(dotnet test:*)",
            "--disable-slash-commands", "--no-session-persistence",
            "--permission-mode", "acceptEdits", "--permission-prompts", "none",
        ], args);
        Assert.Single(args, a => a == "--allowedTools");
    }

    [Theory]
    [InlineData(ToolProfile.None)]
    [InlineData(ToolProfile.WorktreeEdit)]
    [InlineData(ToolProfile.WorktreeRead)]
    public void Other_profiles_ignore_allowed_commands(ToolProfile profile)
    {
        var request = new AgentRequest("r", "m", "p", Path.GetTempPath(), profile, ["dotnet test"], 5);

        Assert.Equal(ClaudeArgs.For(profile), ClaudeAgentRunner.BuildArguments(request).Skip(6));
    }

    [Fact]
    public void Verify_profile_sets_the_bash_timeouts_and_other_profiles_clear_them()
    {
        var saved = BashTimeoutVariables.Select(Environment.GetEnvironmentVariable).ToArray();
        try
        {
            foreach (var n in BashTimeoutVariables) Environment.SetEnvironmentVariable(n, "1");
            var runner = new ClaudeAgentRunner(ClaudeAgentRunnerTests.FakeClaudePath);

            var verify = runner.BuildStartInfo(new AgentRequest("i", "m", "p", Path.GetTempPath(),
                ToolProfile.WorktreeEditVerify, ["dotnet test"], 30));
            Assert.Equal("1800000", verify.Environment["BASH_DEFAULT_TIMEOUT_MS"]);
            Assert.Equal("1800000", verify.Environment["BASH_MAX_TIMEOUT_MS"]);

            foreach (var profile in new[] { ToolProfile.None, ToolProfile.WorktreeEdit, ToolProfile.WorktreeRead })
            {
                var psi = runner.BuildStartInfo(new AgentRequest("i", "m", "p", Path.GetTempPath(), profile));
                foreach (var n in BashTimeoutVariables) Assert.False(psi.Environment.ContainsKey(n));
            }
        }
        finally
        {
            for (var i = 0; i < BashTimeoutVariables.Length; i++)
                Environment.SetEnvironmentVariable(BashTimeoutVariables[i], saved[i]);
        }
    }

    [Fact]
    public void Allow_rules_survive_the_cmd_shim_quoting()
    {
        if (!OperatingSystem.IsWindows()) return;
        var shimDir = Path.Combine(Path.GetTempPath(), "cfactory-shim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shimDir);
        try
        {
            var shim = Path.Combine(shimDir, "claude.cmd");
            File.WriteAllText(shim, "@echo off\r\n");
            var request = new AgentRequest("i", "m", "p", shimDir, ToolProfile.WorktreeEditVerify,
                ["dotnet build -p:UseSharedCompilation=false"], 1);

            var psi = new ClaudeAgentRunner(shim).BuildStartInfo(request);

            Assert.Contains("\"Bash(dotnet build -p:UseSharedCompilation=false:*)\"", psi.Arguments);
        }
        finally
        {
            Directory.Delete(shimDir, true);
        }
    }

    [Fact]
    public void The_child_never_searches_its_working_directory_for_executables()
    {
        // A claude.cmd shim runs through cmd.exe in the worktree, where the agent may have written node.cmd or node.exe.
        // The factory's own environment may already carry the variable (a Claude Code terminal sets it): clear it.
        const string name = "NoDefaultCurrentDirectoryInExePath";
        var saved = Environment.GetEnvironmentVariable(name);
        var shimDir = Path.Combine(Path.GetTempPath(), "cfactory-shim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(shimDir);
        try
        {
            Environment.SetEnvironmentVariable(name, null);
            var shim = Path.Combine(shimDir, "claude.cmd");
            File.WriteAllText(shim, "@echo off\r\n");
            var request = new AgentRequest("implement", "haiku", "hi", shimDir, ToolProfile.WorktreeEdit);

            var viaShim = new ClaudeAgentRunner(shim).BuildStartInfo(request);
            var direct = new ClaudeAgentRunner(ClaudeAgentRunnerTests.FakeClaudePath).BuildStartInfo(request);

            Assert.Equal("cmd.exe", viaShim.FileName);
            Assert.Equal("1", viaShim.Environment[name]);
            Assert.Equal("1", direct.Environment[name]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, saved);
            Directory.Delete(shimDir, true);
        }
    }
}
