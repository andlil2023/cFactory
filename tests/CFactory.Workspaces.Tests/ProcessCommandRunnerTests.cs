using System.Diagnostics;
using CFactory.Core;

namespace CFactory.Workspaces.Tests;

// The PATH lookup test changes process-wide PATH. Keep this entire collection from
// overlapping any other collection so concurrent process launches cannot inherit it.
[CollectionDefinition("Process environment", DisableParallelization = true)]
public sealed class ProcessEnvironmentCollection;

/// <summary>Real processes (cmd.exe, powershell.exe) in temp folders.</summary>
[Collection("Process environment")]
public sealed class ProcessCommandRunnerTests : IDisposable
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(1);
    private readonly string _dir = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "cfactory cmd " + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly ProcessCommandRunner _runner = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); }
        catch (IOException) { /* a killed process may still hold the folder for a moment */ }
    }

    private sealed class Lines
    {
        private readonly List<string> _lines = [];
        private int _inFlight;
        public int MaxInFlight;
        public readonly TaskCompletionSource<string> First = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> All { get { lock (_lines) return [.. _lines]; } }

        public async Task OnLine(string line)
        {
            var now = Interlocked.Increment(ref _inFlight);
            InterlockedMax(ref MaxInFlight, now);
            lock (_lines) _lines.Add(line);
            First.TrySetResult(line);
            await Task.Yield();
            Interlocked.Decrement(ref _inFlight);
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
        }
    }

    private Task<CommandResult> Run(string file, IReadOnlyList<string> args, Lines lines, TimeSpan? timeout = null,
        CancellationToken ct = default) =>
        _runner.RunAsync(new CommandRequest(file, args, _dir, timeout ?? Long), lines.OnLine, ct);

    private async Task<string> EchoAsync(string variable, Dictionary<string, string>? env)
    {
        var lines = new Lines();
        var result = await _runner.RunAsync(
            new CommandRequest("cmd.exe", ["/c", $"echo %{variable}%"], _dir, Long, env), lines.OnLine, default);
        Assert.Equal(0, result.ExitCode);
        return Assert.Single(lines.All);
    }

    [Fact]
    public async Task Direct_execution_does_not_use_a_cmd_shim()
    {
        var shim = Path.Combine(_dir, "tool.cmd");
        File.WriteAllText(shim, "@echo should not run");
        var lines = new Lines();
        await Assert.ThrowsAsync<CommandStartException>(() => _runner.RunAsync(
            new CommandRequest(shim, [], _dir, Long, RequireDirectExecutable: true), lines.OnLine, default));
        Assert.Empty(lines.All);
    }

    [Fact]
    public async Task Env_is_seen_by_the_command_only()
    {
        Assert.Null(Environment.GetEnvironmentVariable("CFACTORY_MY_VAR"));

        Assert.Equal("hello", await EchoAsync("CFACTORY_MY_VAR", new() { ["CFACTORY_MY_VAR"] = "hello" }));
        Assert.Equal("%CFACTORY_MY_VAR%", await EchoAsync("CFACTORY_MY_VAR", null));
        Assert.Null(Environment.GetEnvironmentVariable("CFACTORY_MY_VAR"));
    }

    [Fact]
    public async Task Ordinary_process_cannot_receive_an_inherited_or_configured_final_trx_path()
    {
        const string key = CommandRequest.FinalTrxVariable;
        var previous = Environment.GetEnvironmentVariable(key);
        try
        {
            Environment.SetEnvironmentVariable(key, "not-factory-owned");
            Assert.Equal($"%{key}%", await EchoAsync(key, null));
            Assert.Equal($"%{key}%", await EchoAsync(key, new() { [key] = "not-factory-owned-either" }));
        }
        finally { Environment.SetEnvironmentVariable(key, previous); }
    }

    [Fact]
    public async Task Env_cannot_override_the_current_directory_safety_setting() =>
        Assert.Equal("1", await EchoAsync("NoDefaultCurrentDirectoryInExePath",
            new() { ["NoDefaultCurrentDirectoryInExePath"] = "0" }));

    private string Script(string body)
    {
        var path = Path.Combine(_dir, $"s{Guid.NewGuid():N}.ps1");
        File.WriteAllText(path, body);
        return path;
    }

    private static string[] PowerShell(string script, params string[] args) =>
        ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, .. args];

    private static async Task AssertGoneAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return;
            }
            catch (ArgumentException)
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, $"process {pid} is still running");
            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Exit_code_and_lines_from_stdout_and_stderr_are_reported()
    {
        var lines = new Lines();

        var result = await Run("cmd.exe", ["/c", "echo out-line& echo err-line 1>&2& exit /b 3"], lines);

        Assert.Equal(3, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Contains("out-line", lines.All);
        Assert.Contains("err-line ", lines.All);
        Assert.True(result.Duration > TimeSpan.Zero);
    }

    [Fact]
    public async Task Lines_are_passed_one_at_a_time()
    {
        var lines = new Lines();

        var result = await Run("cmd.exe", ["/c", "for /L %i in (1,1,200) do @(echo o%i& echo e%i 1>&2)"], lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(400, lines.All.Count);
        Assert.Equal(1, lines.MaxInFlight);
        var stdout = lines.All.Where(l => l.StartsWith('o')).ToList();
        Assert.Equal(Enumerable.Range(1, 200).Select(i => $"o{i}"), stdout);
    }

    [Fact]
    public async Task The_working_directory_and_environment_are_set()
    {
        var lines = new Lines();

        var result = await Run("cmd.exe", ["/c", "cd& echo marker=%NoDefaultCurrentDirectoryInExePath%"], lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal([_dir, "marker=1"], lines.All);
    }

    [Fact]
    public async Task An_argument_with_spaces_and_quotes_arrives_as_one_argument()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = Script("""
            [Console]::Out.WriteLine("count=" + $args.Count)
            foreach ($a in $args) { [Console]::Out.WriteLine("[" + $a + "]") }
            """);
        var lines = new Lines();

        var result = await Run("powershell.exe", PowerShell(script, "a b \"c\" d", "e"), lines);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(["count=2", "[a b \"c\" d]", "[e]"], lines.All);
    }

    [Fact]
    public async Task A_missing_executable_throws_CommandStartException()
    {
        var ex = await Assert.ThrowsAsync<CommandStartException>(() =>
            Run("cf-no-such-tool-" + Guid.NewGuid().ToString("N")[..6], [], new Lines()));

        Assert.StartsWith("'cf-no-such-tool-", ex.Message);
        Assert.Contains("' could not be started: ", ex.Message);
    }

    [Fact]
    public async Task A_timeout_kills_the_process_tree_and_reports_TimedOut()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = Script("""
            $child = Start-Process -FilePath ping.exe -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden
            [Console]::Out.WriteLine("" + $PID + " " + $child.Id)
            Start-Sleep -Seconds 120
            """);
        var lines = new Lines();

        // Let PowerShell start both real processes before advancing the command deadline.
        // The independent wall-clock watchdog cancels the command if the fixture never becomes ready.
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var deadline = TimeSpan.FromSeconds(8);
        using var watchdog = new CancellationTokenSource(Long);
        var run = new ProcessCommandRunner(clock).RunAsync(
            new CommandRequest("powershell.exe", PowerShell(script), _dir, deadline), lines.OnLine, watchdog.Token);
        var ready = await lines.First.Task.WaitAsync(watchdog.Token);
        clock.Advance(deadline - TimeSpan.FromMilliseconds(1));
        Assert.False(run.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var result = await run.WaitAsync(watchdog.Token);

        Assert.True(result.TimedOut);
        Assert.Null(result.ExitCode);
        Assert.Equal(deadline, result.Duration);
        var pids = ready.Split(' ').Select(int.Parse).ToList();
        Assert.Equal(2, pids.Count);
        foreach (var pid in pids) await AssertGoneAsync(pid);
    }

    [Fact]
    public async Task Cancellation_throws_and_leaves_no_process()
    {
        if (!OperatingSystem.IsWindows()) return;
        var script = Script("""
            $child = Start-Process -FilePath ping.exe -ArgumentList '-n','120','127.0.0.1' -PassThru -WindowStyle Hidden
            [Console]::Out.WriteLine("" + $PID + " " + $child.Id)
            Start-Sleep -Seconds 120
            """);
        var lines = new Lines();
        using var cts = new CancellationTokenSource();

        var run = Run("powershell.exe", PowerShell(script), lines, ct: cts.Token);
        var first = await lines.First.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        foreach (var pid in first.Split(' ').Select(int.Parse)) await AssertGoneAsync(pid);
    }

    [Fact]
    public async Task A_cmd_file_on_PATH_can_be_run()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = Directory.CreateDirectory(Path.Combine(_dir, "bin")).FullName;
        File.WriteAllText(Path.Combine(bin, "cf-verify-tool.cmd"), "@echo off\r\necho tool says %~1\r\nexit /b 4\r\n");
        var original = Environment.GetEnvironmentVariable("PATH") ?? "";
        var lines = new Lines();
        CommandResult result;
        try
        {
            Environment.SetEnvironmentVariable("PATH", bin + Path.PathSeparator + original);
            result = await Run("cf-verify-tool", ["hello world"], lines);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }

        Assert.Equal(4, result.ExitCode);
        Assert.Equal(["tool says hello world"], lines.All);
    }
}
