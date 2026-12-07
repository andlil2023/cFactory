using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Use the repository's own SDK, build, adapter and settings. No model dispatch or separate discovery.</summary>
public sealed class TestImpactCheck(VerifyCommand command, IWorkspaceProvider workspaces, ICommandRunner commands,
    ITestInputResolver? inputResolver = null) : IAttemptCheck
{
    private sealed class IncompleteMatchException : Exception;

    // Compiler errors can be locationless. For analyzers require a source location as well as a
    // recognized rule family: an adapter/SDK failure with no TRX must not become coding feedback.
    private static bool IsSourceDiagnostic(string line) => Regex.IsMatch(line,
        @"\berror (?:CS|FS|BC|RZ)\d+:?|\.(?:cs|vb|fs|razor|cshtml)\(\d+(?:,\d+){0,3}\):\s+error (?:xUnit|CA|IDE)\d+:",
        RegexOptions.CultureInvariant);

    // TRX runner spans exclude compilation. Union concurrent projects/frameworks instead of summing them.
    internal static long? RunnerMilliseconds(IReadOnlyList<SelectedTestProjectEvidence> results, TimeSpan commandWall)
    {
        if (results.Count == 0 || results.Any(p => !p.StartedAt.HasValue || !p.FinishedAt.HasValue || p.FinishedAt < p.StartedAt)) return null;
        var end = DateTimeOffset.MinValue;
        var total = TimeSpan.Zero;
        foreach (var p in results.OrderBy(p => p.StartedAt))
        {
            var start = p.StartedAt!.Value;
            var finish = p.FinishedAt!.Value;
            if (finish <= end) continue;
            total += finish - (end > start ? end : start);
            end = finish;
        }
        return total <= commandWall ? (long)total.TotalMilliseconds : null;
    }

    private Task ReportAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, string[]? classes, int? resultRows,
        double selectionSeconds, double executionSeconds, string? error, IReadOnlyList<SelectedTestActual>? results = null, string? fallbackReason = null) => services.WriteAsync("test-impact-evidence",
            JsonSerializer.Serialize(new { task = context.TaskNumber, attempt = attempt.Number, command = command.Name,
                classes, resultRows, selectionSeconds, executionSeconds, error, results, fallbackReason }, TaskTestVerificationEvidence.Json));

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct)
    {
        if (!context.Run.FinalVerificationEnrolled)
            throw new StepFailedException("test-impact", "Task selection requires full final verification enrollment.");
        var ws = context.Workspace ?? throw new InvalidOperationException("Missing task workspace.");
        await workspaces.VerifyAsync(ws, ct);
        var timer = Stopwatch.StartNew();
        // Never reinterpret existing filters, loggers or runsettings.
        var project = TaskTestSelection.Target(command);
        if (project is null)
        {
            await services.WriteAsync("system", $"test-impact: keeping original {command.Name} (command has custom scope or settings)");
            await services.WriteAsync("test-impact-input", JsonSerializer.Serialize(new { command.Name, fallback = "original command" }));
            var selection = timer.Elapsed.TotalSeconds;
            timer.Restart();
            string? problem = null;
            try
            {
                var result = await new VerifyCommandCheck(command, commands).CheckAsync(context, attempt, services, ct);
                problem = result?.Summary;
                return result;
            }
            catch (Exception ex) { problem = ex.Message; throw; }
            finally { await ReportAsync(context, attempt, services, null, null, selection, timer.Elapsed.TotalSeconds, problem); }
        }
        var before = await workspaces.SnapshotAsync(ws, ct);
        var originalDiff = before is null ? await workspaces.DiffAsync(ws, ct) : null;
        // Take current names, not an earlier check's snapshot (an intervening build might generate sources).
        var changed = await workspaces.ChangedFilesAsync(ws, ct);
        var ownership = await (inputResolver ?? new EvaluatedTestInputResolver(commands)).ResolveAsync(context.WorkingDirectory, command, ct);
        await services.WriteAsync("test-impact-inputs", JsonSerializer.Serialize(new
        {
            testInputs = ownership.TestFiles.Count, productionInputs = ownership.ProductionFiles.Count, ownership.Limitation
        }));
        await workspaces.VerifyAsync(ws, ct);
        var (classes, fallbackReason, reviewFixtures) = TaskTestSelection.Evaluate(context.WorkingDirectory, project, changed, ownership);
        if (fallbackReason is not null) await services.WriteAsync("system", $"test-impact: {fallbackReason}; verifying original configured scope");
        await services.WriteAsync("test-impact-input", JsonSerializer.Serialize(new { command.Name, classes, fallbackReason }));
        var directory = Directory.CreateTempSubdirectory("cf-task-tests-");
        var ran = 0;
        IReadOnlyList<SelectedTestActual> observed = [];
        string? error = null;
        var selectionSeconds = timer.Elapsed.TotalSeconds;
        timer.Restart();
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var args = new List<string>(command.Args);
                if (classes.Length > 0) args.AddRange(["--filter", string.Join('|', classes.Select(c => "FullyQualifiedName~." + c + "."))]);
                args.AddRange(["--results-directory", directory.FullName, "--logger", "trx;LogFilePrefix=task"]);
                long? runnerMs = null;
                observed = [];
                void Inspect(CommandResult process, IReadOnlyCollection<string> lines)
                {
                    var files = directory.GetFiles("*.trx");
                    var results = files.Select(f => SelectedTestTrx.Read(command.Name, [], f.FullName)).ToArray();
                    runnerMs = RunnerMilliseconds(results, process.Duration);
                    var actual = results.SelectMany(p => p.Actual).ToList();
                    observed = actual;
                    ran += actual.Count;
                    if (process.ExitCode != 0 && !process.TimedOut && (actual.Any(a => a.Outcome == SelectedTestOutcome.Failed) ||
                        lines.Any(IsSourceDiagnostic))) return; // actionable code or assertion failure
                    if (process.TimedOut || process.ExitCode != 0 || results.Any(p => p.Error is not null) || files.Length == 0)
                        throw new StepFailedException("test-impact", $"{command.Name}: test runner did not produce trustworthy results. " +
                            (results.FirstOrDefault(p => p.Error is not null)?.Error ?? string.Join("\n", lines.TakeLast(6))), failureKind: "tool failure");
                    bool Matches(string method, string c) => method.Contains("." + c + ".", StringComparison.Ordinal);
                    if (classes.Length > 0 && (classes.Any(c => !actual.Any(a => Matches(a.Method, c) && a.Outcome == SelectedTestOutcome.Passed)) ||
                        actual.Any(a => !classes.Any(c => Matches(a.Method, c)))))
                        throw new IncompleteMatchException();
                    if (actual.Count == 0 || actual.All(a => a.Outcome == SelectedTestOutcome.Skipped) || actual.Any(a => a.Outcome == SelectedTestOutcome.Failed))
                        throw new StepFailedException("test-impact", $"{command.Name}: no usable passing test run; inspect test discovery/results.", failureKind: "tool failure");
                }
                var name = classes.Length == 0 ? command.Name : command.Name + ".selected";
                var check = new VerifyCommandCheck(command with { Name = name, Args = args }, commands, Inspect);
                AttemptFeedback? feedback;
                try { feedback = await check.CheckAsync(context, attempt, services, ct); }
                catch (IncompleteMatchException)
                {
                    await services.WriteAsync("system", $"test-impact: incomplete class match for {command.Name}; verifying original project scope");
                    foreach (var file in directory.GetFiles("*.trx")) file.Delete();
                    observed = [];
                    classes = [];
                    continue;
                }
                finally
                {
                    if (runnerMs.HasValue) await services.WriteAsync("test-runner-ms", runnerMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                await workspaces.VerifyAsync(ws, ct);
                if (before is not null ? await workspaces.SnapshotAsync(ws, ct) != before : await workspaces.DiffAsync(ws, ct) != originalDiff)
                    throw new StepFailedException("test-impact", "Task changes mutated during test execution; results cannot authorize this candidate.");
                error = feedback?.Summary;
                if (feedback is null)
                    context.TaskTestEvidence.Add(new(command.Name,
                        classes.Length == 0 ? "full configured scope" : "selected classes", classes, observed) { FallbackReason = fallbackReason, ReviewFixtures = reviewFixtures });
                return feedback;
            }
        }
        catch (Exception ex) { error = ex.Message; throw; }
        finally
        {
            await ReportAsync(context, attempt, services, classes, ran, selectionSeconds, timer.Elapsed.TotalSeconds, error, observed, fallbackReason);
            try { directory.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A busy logger must not override the verdict. */ }
        }
    }
}
