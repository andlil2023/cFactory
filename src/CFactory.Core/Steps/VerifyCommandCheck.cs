namespace CFactory.Core;

/// <summary>
/// Runs one verify command (a build or test) in the worktree. A non-zero exit or a timeout rejects the attempt with
/// the end of the command's output as feedback. A command that cannot be started is not a rejection (the agent cannot
/// fix a missing tool): the <see cref="CommandStartException"/> propagates and fails the run.
/// </summary>
public sealed class VerifyCommandCheck(VerifyCommand command, ICommandRunner runner,
    Action<CommandResult, IReadOnlyCollection<string>>? inspect = null) : IAttemptCheck
{
    public const int MaxLineLength = 2000;
    public const int MaxStoredLines = 5000;
    private const int MaxDigestLines = 20000;
    private const string TruncatedMarker = "… [truncated]";

    public VerifyCommand Command { get; } = command;

    internal bool CanObserveCases => ObservesCases(Command);

    // Non-dotnet commands are repository-owned contracts (they may wrap a build).
    // Known test-only invocations cannot serve as the producer for an impact run.
    internal bool CanPrepareTestOutputs => !IsDotnet(Command) || Command.Args.FirstOrDefault() is "build" or "msbuild" ||
        Command.Args.FirstOrDefault() == "test" && !Command.Args.Contains("--no-build");

    private static bool IsDotnet(VerifyCommand command) => Path.GetFileNameWithoutExtension(command.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    internal static bool ObservesCases(VerifyCommand command) => IsDotnet(command) &&
        command.Args.FirstOrDefault() == "test" && !command.Args.Any(a => a == "--" || a.StartsWith('@') ||
            a is "--results-directory" or "-r" || a.StartsWith("--results-directory=", StringComparison.Ordinal));

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services,
        CancellationToken ct)
    {
        var name = Command.Name;
        await services.WriteAsync("system", $"verify {name}: {string.Join(" ", [Command.Command, .. Command.Args])}");

        var tail = new OutputTail(AttemptFeedback.MaxDetails);
        var buffer = new Queue<string>();
        var lines = 0;
        using var report = inspect is null && CanObserveCases && TaskCompletionGoals.From(context)?.HasExecutionRequests == true
            ? TaskCommandReport.Create() : null;
        IReadOnlyList<string> args = report is null ? Command.Args :
            [.. Command.Args, "--results-directory", report.Path, "--logger", "trx;LogFilePrefix=cf-task"];
        var request = new CommandRequest(Command.Command, [.. args], context.WorkingDirectory,
            TimeSpan.FromMinutes(Command.TimeoutMinutes),
            Command.Env.ToDictionary(pair => pair.Key, pair => Environment.ExpandEnvironmentVariables(pair.Value)));
        CommandResult result;
        try
        {
            result = await runner.RunAsync(request, async line =>
            {
                if (line.Length > MaxLineLength) line = line[..MaxLineLength] + TruncatedMarker;
                tail.Add(line);
                buffer.Enqueue(line);
                if (buffer.Count > MaxDigestLines) buffer.Dequeue();
                if (++lines <= MaxStoredLines) await services.WriteAsync("verify", line);
            }, ct);
        }
        catch (CommandStartException ex)
        {
            throw new CommandStartException($"verify '{name}': {ex.Message}");
        }

        if (lines > MaxStoredLines) await services.WriteAsync("system", $"verify {name}: {lines - MaxStoredLines} more lines not shown");

        inspect?.Invoke(result, buffer);
        if (result.TimedOut)
        {
            context.VerifyResults.Add(new VerifyResult(name, false, null, result.Duration));
            await services.WriteAsync("system", $"verify {name}: timed out after {Command.TimeoutMinutes} min");
            return AttemptFeedback.Create(attempt.Number, name, "timeout",
                $"{name} did not finish within {Command.TimeoutMinutes} minutes.", tail.ToString(), []);
        }

        var evidenceFailure = result.ExitCode == 0 && report is not null
            ? await report.ObserveAsync(context, name, attempt, services) : null;
        context.VerifyResults.Add(new VerifyResult(name, result.ExitCode == 0 && evidenceFailure is null, result.ExitCode, result.Duration));
        if (evidenceFailure is not null) return evidenceFailure;
        var duration = Format(result.Duration);
        if (result.ExitCode == 0)
        {
            await services.WriteAsync("system", $"verify {name}: passed in {duration}");
            return null;
        }

        await services.WriteAsync("system", $"verify {name}: failed with exit code {result.ExitCode} after {duration}");
        var diagnostic = VerifyOutputDigest.Build([.. buffer], context.WorkingDirectory, AttemptFeedback.MaxDetails);
        return AttemptFeedback.Create(attempt.Number, name, "exit-code",
            $"{name} failed with exit code {result.ExitCode}.", diagnostic ?? tail.ToString(), []) with
        {
            FailedCases = VerifyOutputDigest.CaseIdentities(buffer),
            FailedSelection = report?.FailureExcerpt(context, name),
            Routing = diagnostic is not null && TaskCompletionGoals.From(context)?.HasExecutionRequests == true
                ? new(VerificationRoute.Candidate, name, false) : null
        };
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
