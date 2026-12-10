using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Use the repository's own SDK, build, adapter and settings. No model dispatch or separate discovery.</summary>
public sealed class TestImpactCheck(VerifyCommand command, IWorkspaceProvider workspaces, ICommandRunner commands,
    ITestInputResolver? inputResolver = null) : IAttemptCheck
{
    internal string CommandName => command.Name;

    private sealed class IncompleteMatchException : Exception;
    private sealed record ProjectInvocation(string Target, string[] Classes, IReadOnlyList<SelectedTestActual> Results, string? Error);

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
        double selectionSeconds, double executionSeconds, string? error, IReadOnlyList<SelectedTestActual>? results = null, string? fallbackReason = null, string[]? targets = null, IReadOnlyList<string>? executedTargets = null, IReadOnlyList<ProjectInvocation>? invocations = null) => services.WriteAsync("test-impact-evidence",
            JsonSerializer.Serialize(new { task = context.TaskNumber, attempt = attempt.Number, command = command.Name,
                classes, resultRows, selectionSeconds, executionSeconds, error, results, fallbackReason, scope = targets is null ? "configured" : "projects", targets, executedTargets, invocations }, TaskTestVerificationEvidence.Json));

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
            await services.WriteAsync("test-impact-ownership-preparation", JsonSerializer.Serialize(new { outcome = "not-attempted", reason = "custom-command", elapsedSeconds = 0d }));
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
        async Task VerifyCandidateAsync()
        {
            await workspaces.VerifyAsync(ws, ct);
            if (before is not null ? await workspaces.SnapshotAsync(ws, ct) != before : await workspaces.DiffAsync(ws, ct) != originalDiff)
                throw new StepFailedException("test-impact", "Task changes mutated during test execution; results cannot authorize this candidate.");
        }
        // Take current names, not an earlier check's snapshot (an intervening build might generate sources).
        var changed = await workspaces.TestImpactChangesAsync(ws, ct);
        var resolver = inputResolver ?? new EvaluatedTestInputResolver(commands);
        var ownership = await resolver.ResolveAsync(context.WorkingDirectory, command, ct);
        var preparationOutcome = "not-attempted";
        var preparationReason = inputResolver is not null ? "injected-resolver" : !ownership.MissingTestImports ? "imports-available-or-unrecoverable" : "unsupported-command";
        var preparationSeconds = 0d;
        if (inputResolver is null && ownership.MissingTestImports && command.Args[0] == "test" &&
            Path.GetFileNameWithoutExtension(command.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
            !command.Args.Contains("--no-restore"))
        {
            // Set before launching: even a failed or cancelled restore can leave generated imports.
            context.MayContainPreparedOwnershipInputs = true;
            var preparationTimer = Stopwatch.StartNew();
            try
            {
            preparationOutcome = "failed";
            preparationReason = "restore-failed";
            var args = new List<string> { "restore", project };
            for (var i = 2; i < command.Args.Count; i++)
            {
                if (command.Args[i] is "-c" or "--configuration") args.Add("-p:Configuration=" + command.Args[++i]);
                else if (command.Args[i] is "-f" or "--framework") args.Add("-p:TargetFramework=" + command.Args[++i]);
                else if (command.Args[i] is "-v" or "--verbosity") { args.Add(command.Args[i]); args.Add(command.Args[++i]); }
                else args.Add(command.Args[i]);
            }
            string reason;
            CommandResult? preparation = null;
            var preparationLines = 0;
            try
            {
                await services.WriteAsync("system", $"test-impact: preparing ownership for {project}");
                preparation = await commands.RunAsync(new CommandRequest(command.Command, args, context.WorkingDirectory,
                    TimeSpan.FromMinutes(Math.Min(command.TimeoutMinutes, 2)), command.Env.ToDictionary(p => p.Key, p => Environment.ExpandEnvironmentVariables(p.Value))),
                    async line =>
                    {
                        if (++preparationLines <= VerifyCommandCheck.MaxStoredLines)
                            await services.WriteAsync("system", line.Length <= VerifyCommandCheck.MaxLineLength ? line : line[..VerifyCommandCheck.MaxLineLength]);
                    }, ct);
                ct.ThrowIfCancellationRequested();
                preparationReason = preparation.TimedOut ? "restore-timeout" : preparation.ExitCode != 0 ? "restore-failed" : "evaluated";
                reason = preparation.TimedOut ? "Ownership preparation timed out." :
                    preparation.ExitCode != 0 ? "Ownership preparation failed." : "Ownership preparation completed; configured scope retained pending validation.";
            }
            catch (CommandStartException)
            {
                ct.ThrowIfCancellationRequested();
                preparationReason = "restore-unavailable";
                reason = "Ownership preparation could not start.";
            }
            await VerifyCandidateAsync();
            changed = await workspaces.TestImpactChangesAsync(ws, ct);
            if (preparation is { ExitCode: 0, TimedOut: false })
            {
                var refreshed = await resolver.ResolveAsync(context.WorkingDirectory, command, ct);
                await VerifyCandidateAsync();
                // A solution evaluated as standalone projects may omit solution-dependent inputs.
                // That limitation applies to fixture filters as well as project dispatch.
                if (refreshed.Limitation is null && refreshed.Projects is { CanDispatchProjects: true })
                {
                    preparationOutcome = "successful";
                    ownership = refreshed;
                }
                else
                {
                    preparationOutcome = "inconclusive";
                    preparationReason = "unusable-evaluation";
                    reason = "Ownership preparation was inconclusive: " + (refreshed.Limitation ?? "evaluated graph unavailable or solution context cannot be reproduced.");
                    ownership = new(new HashSet<string>(), new HashSet<string>(), reason);
                }
            }
            else ownership = new(new HashSet<string>(), new HashSet<string>(), reason);
            preparationSeconds = preparationTimer.Elapsed.TotalSeconds;
            }
            catch (Exception ex)
            {
                // Reporting must not replace cancellation or a candidate-integrity failure.
                try
                {
                    await services.WriteAsync("test-impact-ownership-preparation", JsonSerializer.Serialize(new
                    {
                        outcome = "interrupted", reason = ex is OperationCanceledException ? "cancelled" : "exception",
                        elapsedSeconds = preparationTimer.Elapsed.TotalSeconds
                    }));
                }
                catch { }
                throw;
            }
        }
        else if (inputResolver is null && context.MayContainPreparedOwnershipInputs && ownership.Projects is not null)
        {
            // Evaluation can succeed while reading yesterday's NuGet-generated imports. Do not use
            // that graph for either a project list or a class filter: implicit restore on a narrowed
            // test command cannot discover an affected project that was left out of the command.
            preparationReason = "restore-input-freshness-unverified";
            ownership = new(new HashSet<string>(), new HashSet<string>(),
                "Cannot establish freshness of previously prepared restore inputs; retaining configured scope.");
        }
        await services.WriteAsync("test-impact-ownership-preparation", JsonSerializer.Serialize(new { outcome = preparationOutcome, reason = preparationReason, elapsedSeconds = preparationSeconds }));
        await services.WriteAsync("test-impact-inputs", JsonSerializer.Serialize(new
        {
            testInputs = ownership.TestFiles.Count, productionInputs = ownership.ProductionFiles.Count, ownership.Limitation
        }));
        await workspaces.VerifyAsync(ws, ct);
        var (classes, fallbackReason, reviewFixtures) = TaskTestSelection.Evaluate(context.WorkingDirectory, project, changed, ownership);
        var requested = context.Scope?.Task.Evidence?.FixtureFiles;
        if (requested is { Count: > 0 })
        {
            // Evaluate proof inputs separately: adding a known test must never turn an ambiguous
            // change (or a full-scope baseline) into a narrower class selection.
            var additional = TaskTestSelection.Evaluate(context.WorkingDirectory, project, requested, ownership);
            var hints = requested.Select(p => Path.GetFileNameWithoutExtension(p).Split('.')[0]);
            reviewFixtures = (reviewFixtures ?? []).Concat(classes).Concat(additional.ReviewFixtures ?? [])
                .Concat(hints).Distinct(StringComparer.Ordinal).ToArray();
            if (classes.Length > 0 && additional.Classes.Length > 0 && requested.All(ownership.TestFiles.Contains))
                classes = classes.Union(additional.Classes, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            else
            {
                classes = [];
                fallbackReason ??= additional.FallbackReason ?? "Task evidence requests fixtures beyond the proven selection.";
            }
        }
        var plan = classes.Length == 0 && requested is not { Count: > 0 }
            ? ProjectFallbackPlan.Create(context.WorkingDirectory, changed, ownership) : null;
        var targets = plan?.Select(p => p.Target).ToArray();
        if (targets is not null && fallbackReason is null) fallbackReason = "No safely selected fixtures for affected source inputs.";
        if (fallbackReason is not null) await services.WriteAsync("system", $"test-impact: {fallbackReason}; verifying {(targets is null ? "original configured scope" : "affected projects")}");
        await services.WriteAsync("test-impact-input", JsonSerializer.Serialize(new { command.Name, classes, requestedFixtureFiles = requested, fallbackReason, scope = targets is null ? "configured" : "projects", targets, plan }));
        var directory = Directory.CreateTempSubdirectory("cf-task-tests-");
        var ran = 0;
        var targetIndex = 0;
        var invocationNumber = 0;
        var retryUnfiltered = false;
        var allObserved = new List<SelectedTestActual>();
        var invocations = new List<ProjectInvocation>();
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
                var filters = plan is null ? classes : retryUnfiltered ? [] : plan[targetIndex].Classes;
                if (targets is not null) args[1] = targets[targetIndex];
                var resultDir = directory.CreateSubdirectory((++invocationNumber).ToString());
                if (filters.Length > 0) args.AddRange(["--filter", string.Join('|', filters.Select(c => "FullyQualifiedName~." + c + "."))]);
                args.AddRange(["--results-directory", resultDir.FullName, "--logger", "trx;LogFilePrefix=task"]);
                long? runnerMs = null;
                observed = [];
                void Inspect(CommandResult process, IReadOnlyCollection<string> lines)
                {
                    var files = resultDir.GetFiles("*.trx");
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
                    if (filters.Length > 0 && (filters.Any(c => !actual.Any(a => Matches(a.Method, c) && a.Outcome == SelectedTestOutcome.Passed)) ||
                        actual.Any(a => !filters.Any(c => Matches(a.Method, c)))))
                        throw new IncompleteMatchException();
                    if (actual.Count == 0 || (targets is null && actual.All(a => a.Outcome == SelectedTestOutcome.Skipped)) || actual.Any(a => a.Outcome == SelectedTestOutcome.Failed))
                        throw new StepFailedException("test-impact", $"{command.Name}: no usable passing test run; inspect test discovery/results.", failureKind: "tool failure");
                }
                var name = targets is not null ? command.Name + ".project." + invocationNumber : classes.Length == 0 ? command.Name : command.Name + ".selected";
                var check = new VerifyCommandCheck(command with { Name = name, Args = args }, commands, Inspect);
                AttemptFeedback? feedback;
                string? invocationError = null;
                try
                {
                    feedback = await check.CheckAsync(context, attempt, services, ct);
                    await VerifyCandidateAsync();
                    invocationError = feedback?.Summary;
                }
                catch (Exception ex) when (ex is not IncompleteMatchException)
                {
                    invocationError = ex.Message;
                    throw;
                }
                catch (IncompleteMatchException)
                {
                    await services.WriteAsync("system", $"test-impact: incomplete class match for {command.Name}; verifying original project scope");
                    invocationError = "Incomplete class match";
                    retryUnfiltered = true;
                    classes = [];
                    await VerifyCandidateAsync();
                    continue;
                }
                finally
                {
                    if (targets is not null) invocations.Add(new(targets[targetIndex], filters, observed.ToArray(), invocationError));
                    if (runnerMs.HasValue) await services.WriteAsync("test-runner-ms", runnerMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                error = feedback?.Summary;
                if (targets is not null)
                {
                    if (feedback is null && ++targetIndex < targets.Length)
                    {
                        allObserved.AddRange(observed);
                        observed = [];
                        retryUnfiltered = false;
                        continue;
                    }
                    if (feedback is null)
                    {
                        observed = allObserved.Concat(observed).ToArray();
                        allObserved.Clear();
                        if (observed.All(a => a.Outcome == SelectedTestOutcome.Skipped))
                            throw new StepFailedException("test-impact", $"{command.Name}: no usable passing test run; inspect test discovery/results.", failureKind: "tool failure");
                    }
                }
                if (feedback is null)
                    context.TaskTestEvidence.Add(new(command.Name,
                        targets is not null ? "affected projects: " + string.Join(", ", targets) : classes.Length == 0 ? "full configured scope" : "selected classes", classes, observed) { FallbackReason = fallbackReason, ReviewFixtures = reviewFixtures });
                return feedback;
            }
        }
        catch (Exception ex) { error = ex.Message; throw; }
        finally
        {
            if (targets is not null) observed = invocations.SelectMany(i => i.Results).ToArray();
            await ReportAsync(context, attempt, services, classes, ran, selectionSeconds, timer.Elapsed.TotalSeconds, error, observed, fallbackReason, targets,
                targets is null ? null : invocations.Select(i => i.Target).ToArray(), targets is null ? null : invocations);
            try { directory.Delete(recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A busy logger must not override the verdict. */ }
        }
    }
}
