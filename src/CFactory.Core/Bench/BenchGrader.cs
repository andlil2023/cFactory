using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>One grader command's result. ExitCode is null when the command timed out.</summary>
public sealed record BenchGradeCommand(string Name, int? ExitCode, bool TimedOut, double DurationSeconds, string Output);

/// <summary>What grading stored for an item. Error is set when the grader could not run.</summary>
public sealed record BenchGrade(IReadOnlyList<BenchGradeCommand> Commands, string? Error = null, string? Note = null);

/// <summary>Called by the scheduler for benchmark runs.</summary>
public interface IBenchGrader
{
    /// <summary>Grades a benchmark run that ended Succeeded: grader files, grader commands, result, worktree removal.</summary>
    Task GradeAsync(Run run, CancellationToken ct);

    /// <summary>At startup: an item whose run Succeeded but has no result was cut short; it becomes error.</summary>
    Task RecoverInterruptedAsync();
}

public sealed partial class BenchGrader(IRunStore runs, IBenchStore bench, ICommandRunner commands, IWorkspaceProvider workspaces,
    FactoryConfig config, string stateDirectory) : IBenchGrader
{
    public const int MaxOutputCharacters = 8000;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^bench:(?<case>[a-z0-9-]+)#(?<n>\d+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex SourcePattern();

    public static bool TryParseSource(string source, out string caseName, out int iteration)
    {
        caseName = "";
        iteration = 0;
        var match = SourcePattern().Match(source);
        if (!match.Success || !int.TryParse(match.Groups["n"].Value, out iteration)) return false;
        caseName = match.Groups["case"].Value;
        return true;
    }

    /// <summary>
    /// passed only when the run Succeeded and the grader ran with every command exiting 0; error when the grader could
    /// not run; failed otherwise (a timeout is failed: the change was graded).
    /// </summary>
    public static string ResultOf(RunState state, BenchGrade? grade)
    {
        if (state != RunState.Succeeded) return BenchResults.Failed;
        if (grade is null || grade.Error is not null || grade.Commands.Count == 0) return BenchResults.Error;
        return grade.Commands.All(c => c.ExitCode == 0 && !c.TimedOut) ? BenchResults.Passed : BenchResults.Failed;
    }

    public async Task GradeAsync(Run run, CancellationToken ct)
    {
        if (run.BenchId is not { } benchId || !TryParseSource(run.Source, out var caseName, out var iteration)) return;

        var current = await runs.GetRunAsync(run.Id) ?? run;
        // Grader files are only ever copied for a run whose stored state is Succeeded.
        if (current.State != RunState.Succeeded)
        {
            await bench.SetBenchItemResultAsync(benchId, caseName, iteration, ResultOf(current.State, null), null);
            return;
        }

        var results = new List<BenchGradeCommand>();
        string? error = null;
        try
        {
            await RunGraderAsync(current, caseName, results, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        string? note = null;
        if (current.WorktreePath is not null && current.RepoPath is not null)
        {
            try
            {
                await workspaces.RemoveAsync(current.RepoPath, current.WorktreePath, current.Branch, CancellationToken.None);
                await runs.ClearRunWorktreeAsync(current.Id);
            }
            catch (Exception ex) when (ex is WorkspaceException or IOException or UnauthorizedAccessException)
            {
                note = $"the worktree could not be removed: {ex.Message}";
            }
        }

        var grade = new BenchGrade(results, error, note);
        await bench.SetBenchItemResultAsync(benchId, caseName, iteration, ResultOf(current.State, grade),
            JsonSerializer.Serialize(grade, JsonOptions));
    }

    private async Task RunGraderAsync(Run run, string caseName, List<BenchGradeCommand> results, CancellationToken ct)
    {
        var worktree = run.WorktreePath;
        if (string.IsNullOrEmpty(worktree) || !Directory.Exists(worktree))
            throw new InvalidOperationException("the worktree of the run does not exist");

        var gradeFolder = Path.Combine(config.ResolveBenchPath(stateDirectory), caseName, "grade");
        IReadOnlyList<VerifyCommand> graderCommands;
        var commandsFile = Path.Combine(gradeFolder, "commands.json");
        if (File.Exists(commandsFile))
        {
            try
            {
                graderCommands = BenchCases.ParseCommands(await File.ReadAllTextAsync(commandsFile, ct));
            }
            catch (BenchCaseFormatException ex)
            {
                throw new InvalidOperationException(ex.Message);
            }
        }
        else
        {
            if (run.Repo is null || !config.TryGetRepo(run.Repo, out _, out var repo))
                throw new InvalidOperationException($"repository '{run.Repo}' is not configured");
            graderCommands = repo.Verify;
        }
        if (graderCommands.Count == 0) throw new InvalidOperationException("there are no grader commands");

        try
        {
            CopyGradeFiles(Path.Combine(gradeFolder, "files"), worktree);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"the grader files could not be copied: {ex.Message}");
        }

        foreach (var command in graderCommands)
        {
            var tail = new StringBuilder();
            var request = new CommandRequest(command.Command, [.. command.Args], worktree,
                TimeSpan.FromMinutes(command.TimeoutMinutes),
                command.Env.ToDictionary(pair => pair.Key, pair => Environment.ExpandEnvironmentVariables(pair.Value)));
            CommandResult result;
            try
            {
                result = await commands.RunAsync(request, line =>
                {
                    tail.Append(line).Append('\n');
                    if (tail.Length > MaxOutputCharacters * 2) tail.Remove(0, tail.Length - MaxOutputCharacters);
                    return Task.CompletedTask;
                }, ct);
            }
            catch (CommandStartException ex)
            {
                throw new InvalidOperationException($"grader command '{command.Name}' could not be started: {ex.Message}");
            }

            var output = tail.ToString();
            if (output.Length > MaxOutputCharacters) output = output[^MaxOutputCharacters..];
            results.Add(new BenchGradeCommand(command.Name, result.TimedOut ? null : result.ExitCode, result.TimedOut,
                result.Duration.TotalSeconds, output));
        }
    }

    private static void CopyGradeFiles(string filesFolder, string worktree)
    {
        if (!Directory.Exists(filesFolder)) return;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worktree)) + Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(filesFolder, "*", SearchOption.AllDirectories))
        {
            var target = Path.GetFullPath(Path.Combine(root, Path.GetRelativePath(filesFolder, file)));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"'{file}' would be copied outside the worktree");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    public async Task RecoverInterruptedAsync()
    {
        foreach (var run in await bench.ListBenchesAsync())
            foreach (var item in await bench.ListBenchItemsAsync(run.Id))
            {
                if (item.Result is not null) continue;
                var itemRun = await runs.GetRunAsync(item.RunId);
                if (itemRun is not { State: RunState.Succeeded }) continue;
                var grade = new BenchGrade([], "grading interrupted");
                await bench.SetBenchItemResultAsync(item.BenchId, item.CaseName, item.Iteration, BenchResults.Error,
                    JsonSerializer.Serialize(grade, JsonOptions));
            }
    }
}
