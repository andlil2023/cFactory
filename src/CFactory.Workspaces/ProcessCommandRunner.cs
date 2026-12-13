using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using CFactory.Core;

namespace CFactory.Workspaces;

/// <summary>
/// Runs a verify command as a child process: no shell, the file name resolved on PATH (a .cmd/.bat goes through
/// <c>cmd.exe /s /c</c>), stdin closed, stdout and stderr forwarded line by line.
/// </summary>
public sealed class ProcessCommandRunner(TimeProvider clock) : ISeparatedCommandRunner
{
    public ProcessCommandRunner() : this(TimeProvider.System) { }

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    /// <summary>
    /// How long output is still read once the process has exited. A descendant that inherited the pipes and
    /// outlives the process must not hold the call; whatever it writes after this is dropped.
    /// </summary>
    private static readonly TimeSpan OutputGrace = TimeSpan.FromSeconds(10);

    /// <summary>Longer timeouts than a timer supports mean no timeout.</summary>
    private static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue);

    public Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct) =>
        RunCoreAsync(request, onLine, onLine, ct);

    public Task<CommandResult> RunSeparatedAsync(CommandRequest request, Func<string, Task> onStdout, Func<string, Task> onStderr, CancellationToken ct) =>
        RunCoreAsync(request, onStdout, onStderr, ct);

    private async Task<CommandResult> RunCoreAsync(CommandRequest request, Func<string, Task> onStdout, Func<string, Task> onStderr, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var process = new Process { StartInfo = BuildStartInfo(request) };
        var started = clock.GetTimestamp();
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new CommandStartException($"'{request.FileName}' could not be started: {ex.Message}");
        }

        using var timeout = request.Timeout < MaxTimeout
            ? new CancellationTokenSource(request.Timeout, clock) : new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var forwarder = new LineForwarder(onStdout, onStderr);
        Task pumps = Task.CompletedTask;
        try
        {
            // Nothing is ever sent on stdin: closing it makes any attempt to prompt fail at once.
            process.StandardInput.Close();
            // Both pipes are drained concurrently so that neither can fill up and block the child.
            pumps = Task.WhenAll(
                PumpAsync(process, process.StandardOutput, forwarder, false),
                PumpAsync(process, process.StandardError, forwarder, true));
            try
            {
                // A pump whose onLine throws kills the tree, so the wait ends and the pump's exception surfaces below.
                await process.WaitForExitAsync(linked.Token);
                await pumps.WaitAsync(OutputGrace, linked.Token);
            }
            catch (TimeoutException)
            {
                // The process exited but a descendant still holds its output pipes.
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested)
            {
                KillTree(process);
                // Forward what the killed tree had already written.
                try { await pumps.WaitAsync(OutputGrace, CancellationToken.None); }
                catch (Exception) { /* a pipe still held by an orphan, or onLine failed after the timeout */ }
                return new CommandResult(null, true, clock.GetElapsedTime(started));
            }

            return new CommandResult(process.ExitCode, false, clock.GetElapsedTime(started));
        }
        finally
        {
            // Covers cancellation, timeout and every exception: nothing the call started may outlive it.
            KillTree(process);
            // No onLine after the call returns: wait for one in flight, then refuse the rest.
            await forwarder.CloseAsync();
            // Disposing closes the pipes; while a pump still blocks on one (held by an orphan) that waits for the pump.
            if (pumps.IsCompleted) process.Dispose();
            else _ = pumps.ContinueWith(_ => process.Dispose(), TaskScheduler.Default);
        }
    }

    private static ProcessStartInfo BuildStartInfo(CommandRequest request)
    {
        var name = request.FileName;
        // A relative path with a folder means a file in the working directory, not in the factory's own one.
        if (!Path.IsPathRooted(name) && (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar)))
            name = Path.Combine(request.WorkingDirectory, name);
        var (fileName, prefix) = ExecutableResolver.Resolve(name);
        if (request.RequireDirectExecutable && (prefix.Length != 0 || !Path.IsPathFullyQualified(fileName) || !File.Exists(fileName)))
            throw new CommandStartException($"'{request.FileName}' requires an executable on PATH, not a shell wrapper.");

        var psi = new ProcessStartInfo(fileName)
        {
            WorkingDirectory = request.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (prefix.Length == 0)
        {
            foreach (var arg in request.Args) psi.ArgumentList.Add(arg);
        }
        else
        {
            // cmd.exe /c needs the whole command wrapped in one more pair of quotes: /s /c ""path" args"
            var quotedPath = prefix["/c ".Length..];
            psi.Arguments = $"/s /c \"{quotedPath} {string.Join(' ', request.Args.Select(ExecutableResolver.QuoteForCmd))}\"";
        }

        // Set first, so that the safety setting below always wins.
        if (request.Env is not null)
            foreach (var (key, value) in request.Env) psi.Environment[key] = value;

        // Only a factory-created final command channel may set this path; ignore inherited/configured values.
        psi.Environment.Remove(CommandRequest.FinalTrxVariable);
        if (request.FinalTrxPath is { } trx) psi.Environment[CommandRequest.FinalTrxVariable] = trx;

        // The working directory is the worktree: programs the command starts by bare name are never taken from it.
        psi.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        return psi;
    }

    private static async Task PumpAsync(Process process, StreamReader reader, LineForwarder forwarder, bool stderr)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!await forwarder.ForwardAsync(line, stderr)) return;
            }
        }
        catch
        {
            // onLine failed (or the pipe broke): stop the child so the call can end and report it.
            KillTree(process);
            throw;
        }
    }

    private static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Exited or access denied while exiting; nothing more to do.
        }
    }

    /// <summary>Passes lines to onLine one at a time, from either pipe, until closed.</summary>
    private sealed class LineForwarder(Func<string, Task> onStdout, Func<string, Task> onStderr)
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private bool _closed;

        /// <summary>False once closed: the line was dropped.</summary>
        public async Task<bool> ForwardAsync(string line, bool stderr)
        {
            await _gate.WaitAsync();
            try
            {
                if (_closed) return false;
                await (stderr ? onStderr : onStdout)(line);
                return true;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task CloseAsync()
        {
            await _gate.WaitAsync();
            _closed = true;
            _gate.Release();
        }
    }
}
