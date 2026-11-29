namespace CFactory.Core;

/// <summary>
/// One command the factory runs itself: no shell, the file name and arguments as given. Env holds variables (already
/// expanded) set on the started process only; null means none. RequireDirectExecutable permits only a resolved executable, not a shell shim.
/// </summary>
public sealed record CommandRequest(string FileName, IReadOnlyList<string> Args, string WorkingDirectory, TimeSpan Timeout,
    IReadOnlyDictionary<string, string>? Env = null, bool RequireDirectExecutable = false, bool StandardOutputOnly = false);

/// <summary>ExitCode is null when the command timed out (and was killed).</summary>
public sealed record CommandResult(int? ExitCode, bool TimedOut, TimeSpan Duration);

/// <summary>The executable is missing or cannot be started.</summary>
public sealed class CommandStartException(string message) : Exception(message);

public interface ICommandRunner
{
    /// <summary>
    /// Runs the command to completion or until its timeout. <paramref name="onLine"/> receives every stdout and
    /// stderr line in arrival order, one call at a time. With StandardOutputOnly, stderr is drained but not forwarded,
    /// allowing callers to parse machine-readable stdout without diagnostics. Throws <see cref="CommandStartException"/> when the
    /// command cannot be started and OperationCanceledException on <paramref name="ct"/> (after killing the tree).
    /// </summary>
    Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct);
}
