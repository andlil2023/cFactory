using System.Text.Json;
using System.Text.RegularExpressions;
using CFactory.Core.TestImpact;

namespace CFactory.Core;

/// <summary>
/// Runs, instead of a configured dotnet test command, only the tests that reach the task's changed lines: tests that
/// reference a changed member directly, then tests one production method away, then the test assemblies of changed
/// non-C# project files while the time budget lasts. Selection reads the already built assemblies as data and depends
/// only on the worktree, its diff and the configuration. It never runs the full configured suite.
/// </summary>
public sealed class TestImpactCheck(VerifyCommand replaced, TestImpactConfig config, IWorkspaceProvider workspaces,
    ICommandRunner commands, TimeProvider? time = null) : IAttemptCheck
{
    internal string CommandName => replaced.Name;

    private sealed record Tier(string Name, IReadOnlyList<TestCase> Tests, bool Budgeted);

    private sealed class Counts
    {
        public int Direct { get; set; }
        public int OneHop { get; set; }
        public int Unmappable { get; set; }

        public void Add(string tier, int count)
        {
            if (tier == "direct") Direct += count;
            else if (tier == "oneHop") OneHop += count;
            else Unmappable += count;
        }
    }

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

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct)
    {
        if (!context.Run.FinalVerificationEnrolled)
            throw new StepFailedException("test-impact", "Task selection requires full final verification enrollment.");
        var ws = context.Workspace ?? throw new InvalidOperationException("Missing task workspace.");
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var ran = new Counts();
        var trimmed = new Counts();
        var rows = new List<SelectedTestActual>();
        var skipped = new List<string>();
        var failing = false;
        var selectionSeconds = 0d;
        long? executionStart = null;
        string? error = null;
        DirectoryInfo? directory = null;
        try
        {
            await workspaces.VerifyAsync(ws, ct);
            var before = await workspaces.SnapshotAsync(ws, ct);
            var originalDiff = before is null ? await workspaces.DiffAsync(ws, ct) : null;
            async Task VerifyUnchangedAsync()
            {
                await workspaces.VerifyAsync(ws, ct);
                if (before is not null ? await workspaces.SnapshotAsync(ws, ct) != before : await workspaces.DiffAsync(ws, ct) != originalDiff)
                    throw new StepFailedException("test-impact", "Task changes mutated during test execution; results cannot authorize this candidate.");
            }

            var resolved = RepositoryAssemblies.Resolve(context.WorkingDirectory, config.TestAssemblies);
            if (resolved.UnmatchedPatterns.Count > 0)
                throw new StepFailedException("test-impact", $"No test assembly matches '{resolved.UnmatchedPatterns[0]}' after the build.",
                    failureKind: "tool failure");
            // One image per simple name: the first path in ordinal order wins.
            var byName = resolved.TestAssemblies.GroupBy(p => Path.GetFileNameWithoutExtension(p), StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var group in byName)
                foreach (var duplicate in group.Skip(1))
                    await services.WriteAsync("system", $"test-impact: skipped duplicate assembly {duplicate} (already read {group.First()})");
            var testDlls = byName.ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var map = ReadMap(testDlls.Values, resolved.ProductionAssemblies);

            var worktree = Path.GetFullPath(context.WorkingDirectory);
            string? ReadCurrent(string relative)
            {
                if (!RepositoryAssemblies.Contained(worktree, relative)) return null;
                try { return File.ReadAllText(Path.GetFullPath(relative, worktree)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
            }
            var changes = ChangedMembers.From(originalDiff ?? await workspaces.DiffAsync(ws, ct), ReadCurrent);
            var evidence = context.Scope?.Task.Evidence;
            var selection = TestSelector.Select(map, new SelectionRequest(changes, resolved.ProjectFiles,
                evidence?.FixtureFiles ?? [], ReadCurrent, evidence?.RequiredTests ?? []));
            selectionSeconds = clock.GetElapsedTime(started).TotalSeconds;

            static string[] Names(IEnumerable<TestCase> tests) => [.. tests.Select(t => t.FullyQualifiedName)];
            await services.WriteAsync("test-impact-selection", JsonSerializer.Serialize(new
            {
                task = context.TaskNumber, attempt = attempt.Number, command = replaced.Name,
                direct = Names(selection.Direct), oneHop = Names(selection.OneHop),
                unmappable = selection.Unmappable.Select(Names).ToArray(),
                leftToFinalRun = selection.LeftToFinalRun, changedMembers = changes.Members.Count, selectionSeconds
            }, TaskTestVerificationEvidence.Json));
            if (selection.LeftToFinalRun.Count > 0)
                await services.WriteAsync("system", "test-impact: left to the final run: " + string.Join(", ", selection.LeftToFinalRun));

            Tier[] tiers =
            [
                new("direct", selection.Direct, Budgeted: false),
                new("oneHop", selection.OneHop, Budgeted: true),
                .. selection.Unmappable.Select(list => new Tier("unmappable", list, Budgeted: true)),
            ];
            if (tiers.All(t => t.Tests.Count == 0))
            {
                await services.WriteAsync("system", "test-impact: no related tests for this change; left to the final run");
                context.TaskTestEvidence.Add(new(replaced.Name, "selected tests", [], rows));
                return null;
            }

            directory = Directory.CreateTempSubdirectory("cf-task-tests-");
            executionStart = clock.GetTimestamp();
            var invocation = 0;
            foreach (var tier in tiers)
            {
                if (tier.Tests.Count == 0) continue;
                if (tier.Budgeted && clock.GetElapsedTime(executionStart.Value).TotalSeconds >= config.BudgetSeconds)
                {
                    trimmed.Add(tier.Name, tier.Tests.Count);
                    continue;
                }
                foreach (var group in tier.Tests.GroupBy(t => t.Assembly, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    var dir = directory.CreateSubdirectory((++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var feedback = await RunAsync(context, attempt, services, tier.Name, group.Key, testDlls[group.Key], [.. group],
                        map.Tests.Where(t => t.Assembly == group.Key).ToArray(), dir, rows, skipped, ct);
                    ran.Add(tier.Name, group.Count());
                    await VerifyUnchangedAsync();
                    if (feedback is not null)
                    {
                        error = feedback.Summary;
                        return feedback;
                    }
                }
            }
            context.TaskTestEvidence.Add(new(replaced.Name, "selected tests", [], rows));
            return null;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            failing = true;
            throw;
        }
        finally
        {
            try { directory?.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A busy logger must not override the verdict. */ }
            try
            {
                // A skipped selected test does not fail the check (a test may carry an explicit Skip, and the final
                // run covers everything), but it must be visible.
                if (skipped.Count > 0)
                    await services.WriteAsync("system",
                        $"test-impact: {skipped.Count} selected tests did not execute (skipped): {string.Join(", ", skipped.Take(10))}");
                await services.WriteAsync("test-impact-evidence", JsonSerializer.Serialize(new
                {
                    task = context.TaskNumber, attempt = attempt.Number, command = replaced.Name, resultRows = rows.Count,
                    selectionSeconds, executionSeconds = executionStart is { } s ? clock.GetElapsedTime(s).TotalSeconds : 0d,
                    error, results = rows, ran, trimmed, skipped = skipped.Count
                }, TaskTestVerificationEvidence.Json));
            }
            catch (Exception) when (failing) { /* Reporting must not hide the original failure. */ }
        }
    }

    private static ReferenceMap ReadMap(IEnumerable<string> tests, IEnumerable<string> production)
    {
        var streams = new List<FileStream>();
        try
        {
            var images = new List<AssemblyImage>();
            foreach (var (path, isTest) in tests.Select(p => (p, true)).Concat(production.Select(p => (p, false))))
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                streams.Add(stream);
                images.Add(new AssemblyImage(Path.GetFileNameWithoutExtension(path), stream, isTest));
            }
            return ReferenceMapReader.Read(images);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            throw new StepFailedException("test-impact", $"Cannot read the built assemblies: {ex.Message}", failureKind: "tool failure");
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    /// <summary>One runner invocation for the selected tests of one assembly. Null when they all ran and passed.</summary>
    private async Task<AttemptFeedback?> RunAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, string tier,
        string assembly, string dll, IReadOnlyList<TestCase> selected, IReadOnlyList<TestCase> allInAssembly, DirectoryInfo dir,
        List<SelectedTestActual> rows, List<string> skipped, CancellationToken ct)
    {
        var settings = Path.Combine(dir.FullName, "task.runsettings");
        await File.WriteAllTextAsync(settings, SelectionFilter.RunSettings(SelectionFilter.Expression(selected, allInAssembly)), ct);
        var results = dir.CreateSubdirectory("results");
        var command = replaced with
        {
            Name = $"{replaced.Name}.{tier}.{assembly}",
            Args = ["test", dll, "--nologo", "--settings", settings, "--results-directory", results.FullName, "--logger", "trx;LogFilePrefix=task"],
        };
        long? runnerMs = null;
        void Inspect(CommandResult process, IReadOnlyCollection<string> lines)
        {
            var files = results.GetFiles("*.trx", SearchOption.AllDirectories);
            var read = files.Select(f => SelectedTestTrx.Read(replaced.Name, [], f.FullName)).ToArray();
            runnerMs = RunnerMilliseconds(read, process.Duration);
            var actual = read.SelectMany(p => p.Actual).ToList();
            rows.AddRange(actual);
            if (process.ExitCode != 0 && !process.TimedOut &&
                (actual.Any(a => a.Outcome == SelectedTestOutcome.Failed) || lines.Any(IsSourceDiagnostic)))
                return; // actionable code or assertion failure
            if (process.TimedOut || process.ExitCode != 0 || files.Length == 0 || read.Any(p => p.Error is not null))
                throw new StepFailedException("test-impact", $"{command.Name}: test runner did not produce trustworthy results. " +
                    (read.FirstOrDefault(p => p.Error is not null)?.Error ?? string.Join("\n", lines.TakeLast(6))), failureKind: "tool failure");
            if (actual.Any(a => a.Outcome == SelectedTestOutcome.Failed))
                throw new StepFailedException("test-impact", $"{command.Name}: a test failed although the runner reported success.",
                    failureKind: "tool failure");
            var reported = actual.Select(a => a.Method).ToHashSet(StringComparer.Ordinal);
            if (selected.FirstOrDefault(t => !reported.Contains(t.FullyQualifiedName)) is { } missing)
                throw new StepFailedException("test-impact", $"{command.Name}: selected test {missing.FullyQualifiedName} is absent from the results.",
                    failureKind: "tool failure");
            skipped.AddRange(selected.Select(t => t.FullyQualifiedName)
                .Where(name => actual.Where(a => a.Method == name).All(a => a.Outcome == SelectedTestOutcome.Skipped)));
        }
        try { return await new VerifyCommandCheck(command, commands, Inspect).CheckAsync(context, attempt, services, ct); }
        finally
        {
            if (runnerMs.HasValue) await services.WriteAsync("test-runner-ms", runnerMs.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
