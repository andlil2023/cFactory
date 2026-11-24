namespace CFactory.Core;

/// <summary>
/// Runs one verify command (a build or test) in the worktree. A non-zero exit or a timeout rejects the attempt with
/// the end of the command's output as feedback. A command that cannot be started is not a rejection (the agent cannot
/// fix a missing tool): the <see cref="CommandStartException"/> propagates and fails the run.
/// </summary>
public sealed class VerifyCommandCheck(VerifyCommand command, ICommandRunner runner) : IAttemptCheck
{
    public const int MaxLineLength = 2000;
    public const int MaxStoredLines = 5000;
    private const string TruncatedMarker = "… [truncated]";

    public VerifyCommand Command { get; } = command;

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt,
        Func<string, string, Task> write, CancellationToken ct)
    {
        var name = Command.Name;
        await write("system", $"verify {name}: {string.Join(" ", [Command.Command, .. Command.Args])}");

        var tail = new OutputTail(AttemptFeedback.MaxDetails);
        var lines = 0;
        var request = new CommandRequest(Command.Command, [.. Command.Args], context.WorkingDirectory,
            TimeSpan.FromMinutes(Command.TimeoutMinutes));
        CommandResult result;
        try
        {
            result = await runner.RunAsync(request, async line =>
            {
                if (line.Length > MaxLineLength) line = line[..MaxLineLength] + TruncatedMarker;
                tail.Add(line);
                if (++lines <= MaxStoredLines) await write("verify", line);
            }, ct);
        }
        catch (CommandStartException ex)
        {
            throw new CommandStartException($"verify '{name}': {ex.Message}");
        }

        if (lines > MaxStoredLines) await write("system", $"verify {name}: {lines - MaxStoredLines} more lines not shown");

        if (result.TimedOut)
        {
            await write("system", $"verify {name}: timed out after {Command.TimeoutMinutes} min");
            return AttemptFeedback.Create(attempt.Number, name, "timeout",
                $"{name} did not finish within {Command.TimeoutMinutes} minutes.", tail.ToString(), []);
        }

        var duration = Format(result.Duration);
        if (result.ExitCode == 0)
        {
            await write("system", $"verify {name}: passed in {duration}");
            return null;
        }

        await write("system", $"verify {name}: failed with exit code {result.ExitCode} after {duration}");
        return AttemptFeedback.Create(attempt.Number, name, "exit-code",
            $"{name} failed with exit code {result.ExitCode}.", tail.ToString(), []);
    }

    private static string Format(TimeSpan duration) => $"{(int)duration.TotalMinutes}:{duration.Seconds:00}";

    /// <summary>The last lines of the output, at least <c>capacity</c> characters of them when there are that many.</summary>
    private sealed class OutputTail(int capacity)
    {
        private readonly Queue<string> _lines = new();
        private int _length;

        public void Add(string line)
        {
            _lines.Enqueue(line);
            _length += line.Length + 1;
            // Drop the oldest line only while what remains still fills the capacity.
            while (_lines.Count > 1 && _length - (_lines.Peek().Length + 1) >= capacity)
                _length -= _lines.Dequeue().Length + 1;
        }

        public override string ToString() => string.Join("\n", _lines);
    }
}
