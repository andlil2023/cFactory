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
    ICommandRunner commands, TimeProvider? time = null, IReadOnlyList<string>? alsoReplaces = null,
    IReadOnlyList<VerifyCommand>? configuredCommands = null) : IAttemptCheck
{
    internal const string SelectionScope = "selected tests";
    internal string CommandName => replaced.Name;

    /// <summary>Further replaced commands this check stands for: one selection covers every test assembly.</summary>
    internal IReadOnlyList<string> AlsoReplaces { get; } = alsoReplaces ?? [];

    internal IReadOnlyList<VerifyCommand> ConfiguredCommands { get; } = configuredCommands ?? [replaced];

    private bool UseConfiguredScope => ConfiguredCommands.Any(c => c.Args.Any(a => a is "--" or "--filter" or "--settings" or "-s" ||
        a.StartsWith("--filter=", StringComparison.Ordinal) || a.StartsWith("--settings=", StringComparison.Ordinal)));

    internal bool UsesImpactSelection => !UseConfiguredScope;
    internal bool CanObserveCases => UsesImpactSelection || ConfiguredCommands.Any(c => VerifyCommandCheck.ObservesCases(c));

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
        // Impact constructs its own filters. It must not bypass an explicit configured filter or runsettings.
        // Leave the separately guarded final-suite repair protocol on its existing selected path.
        if (UseConfiguredScope && context.Scope?.Task.Evidence?.IsFinalCommandRepair != true)
        {
            await services.WriteAsync("system", "test-impact: using configured test scope (filters or runsettings are present)");
            var before = await workspaces.VerificationCandidateAsync(ws, ct);
            foreach (var command in ConfiguredCommands)
            {
                var failure = await new VerifyCommandCheck(command, commands).CheckAsync(context, attempt, services, ct);
                if (before is not null && await workspaces.VerificationCandidateAsync(ws, ct) != before)
                    throw new StepFailedException("test-impact", "Candidate changed during the configured test invocation.");
                if (failure is not null) return failure;
            }
            return null;
        }
        var clock = time ?? TimeProvider.System;
        var started = clock.GetTimestamp();
        var ran = new Counts();
        var trimmed = new Counts();
        var unmappableIndex = -1;
        var unmappableListsRun = 0; // lists, counted from the first, whose invocations started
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
            var testDlls = TestImpactInputs.TestAssembliesByName(resolved);
            foreach (var (duplicate, kept) in resolved.Duplicates)
                await services.WriteAsync("system", $"test-impact: skipped duplicate assembly {duplicate} (already read {kept})");
            foreach (var orphan in resolved.SkippedTestAssemblies)
                await services.WriteAsync("system", $"test-impact: skipped test assembly with no project {orphan}");
            var map = TestImpactInputs.ReadMap(testDlls.Values, resolved.ProductionAssemblies);

            var readCurrent = TestImpactInputs.ReadCurrent(context.WorkingDirectory);
            var changes = ChangedMembers.From(originalDiff ?? await workspaces.DiffAsync(ws, ct), readCurrent);
            var originalEvidence = context.Scope?.Task.Evidence;
            var goals = TaskCompletionGoals.From(context);
            var evidence = originalEvidence?.IsFinalCommandRepair == true ? originalEvidence : goals?.PlannedEvidence;
            var projects = testDlls.ToDictionary(p => p.Key,
                p => TaskExecutionProof.ProjectForBinary(resolved.ProjectAssemblyNames, context.WorkingDirectory, p.Value), StringComparer.Ordinal);
            var fixtures = (evidence?.FixtureFiles ?? []).Select(f => TaskExecutionProof.Fixture(f, resolved.ProjectFiles, readCurrent)).ToArray();
            var requested = (evidence?.RequiredCases ?? []).ToLookup(r => (r.Project, r.Method));
            bool FixtureTest(TestCase t) => projects[t.Assembly] is { } project &&
                fixtures.Any(f => f.Project == project && f.Types.Contains(t.FixtureType, StringComparer.Ordinal));
            ProofGap Describe(TestCase test)
            {
                var project = projects[test.Assembly];
                var index = Array.FindIndex(fixtures, f => f.Project == project && f.Types.Contains(test.FixtureType));
                var name = test.FullyQualifiedName;
                return new(name, name, project, requested[(project!, name)].FirstOrDefault()?.CaseName, testDlls[test.Assembly])
                {
                    Fixture = index < 0 ? null : evidence!.FixtureFiles![index],
                    Members = index < 0 ? null : map.Tests.Where(t => t.Assembly == test.Assembly && fixtures[index].Types.Contains(t.FixtureType))
                        .Select(t => t.FullyQualifiedName).ToArray()
                };
            }
            var selection = TestSelector.Select(map, new SelectionRequest(changes, resolved.ProjectFiles,
                originalEvidence?.IsFinalCommandRepair == true ? evidence?.FixtureFiles ?? [] : [], readCurrent, evidence?.RequiredTests ?? [])
            {
                AdditionalDirect = t => FixtureTest(t) || (projects[t.Assembly] is { } project && requested.Contains((project, t.FullyQualifiedName)))
            });
            // Members of types no read assembly defines or references: their tests cannot be found by the map.
            string[] unmapped = [.. changes.Members.Where(m => map.MembersOf(m.Type).Count == 0)
                .Select(m => $"{m.Type}::{m.Member}").Distinct(StringComparer.Ordinal)];
            selectionSeconds = clock.GetElapsedTime(started).TotalSeconds;

            static string[] Names(IEnumerable<TestCase> tests) => [.. tests.Select(t => t.FullyQualifiedName)];
            await services.WriteAsync("test-impact-selection", JsonSerializer.Serialize(new
            {
                task = context.TaskNumber, attempt = attempt.Number, command = replaced.Name,
                direct = Names(selection.Direct), oneHop = Names(selection.OneHop),
                unmappable = selection.Unmappable.Select(Names).ToArray(),
                leftToFinalRun = selection.LeftToFinalRun, changedMembers = changes.Members.Count, selectionSeconds,
                unmatchedRequiredTests = selection.UnmatchedRequiredTests, unmappedChangedMembers = unmapped
            }, TaskTestVerificationEvidence.Json));
            if (AlsoReplaces.Count > 0)
                await services.WriteAsync("system",
                    $"test-impact: also replaces {string.Join(", ", AlsoReplaces)}; one selection covers all test assemblies");
            if (selection.LeftToFinalRun.Count > 0)
                await services.WriteAsync("system", "test-impact: left to the final run: " + string.Join(", ", selection.LeftToFinalRun));
            if (selection.UnmatchedRequiredTests.Count > 0)
                await services.WriteAsync("system",
                    "test-impact: required tests not found in the map: " + string.Join(", ", selection.UnmatchedRequiredTests.Take(10)));
            if (unmapped.Length > 0)
                await services.WriteAsync("system", "test-impact: changed members not in the map: " + string.Join(", ", unmapped.Take(10)));

            Tier[] tiers =
            [
                new("direct", selection.Direct, Budgeted: false),
                new("oneHop", selection.OneHop, Budgeted: true),
                .. selection.Unmappable.Select(list => new Tier("unmappable", list, Budgeted: true)),
            ];
            if (tiers.All(t => t.Tests.Count == 0))
            {
                await services.WriteAsync("system", "test-impact: no related tests for this change; left to the final run");
                context.TaskTestEvidence.Add(new(replaced.Name, SelectionScope, [], rows));
                return null;
            }

            directory = Directory.CreateTempSubdirectory("cf-task-tests-");
            executionStart = clock.GetTimestamp();
            var invocation = 0;
            foreach (var tier in tiers)
            {
                if (tier.Name == "unmappable") unmappableIndex++;
                if (tier.Tests.Count == 0) continue;
                if (tier.Budgeted && clock.GetElapsedTime(executionStart.Value).TotalSeconds >= config.BudgetSeconds)
                {
                    trimmed.Add(tier.Name, tier.Tests.Count);
                    continue;
                }
                if (tier.Name == "unmappable") unmappableListsRun = unmappableIndex + 1;
                foreach (var group in tier.Tests.GroupBy(t => t.Assembly, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    var dir = directory.CreateSubdirectory((++invocation).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    var feedback = await RunAsync(context, attempt, services, tier.Name, group.Key, testDlls[group.Key], [.. group],
                        map.Tests.Where(t => t.Assembly == group.Key).ToArray(), dir, rows, skipped, ct,
                        context.Scope?.RequireVerifiedResults == true || goals?.HasExecutionRequests == true ? projects[group.Key] : null, Describe);
                    ran.Add(tier.Name, group.Count());
                    await VerifyUnchangedAsync();
                    if (feedback is not null)
                    {
                        error = feedback.Summary;
                        var failed = rows.Where(r => r.Outcome == SelectedTestOutcome.Failed).Select(r => r.TestName).ToArray();
                        return feedback with
                        {
                            FailedCases = failed.Length == 0 ? feedback.FailedCases : failed,
                            FailedSelection = new(replaced.Name, SelectionScope, [], rows)
                        };
                    }
                }
            }
            context.TaskTestEvidence.Add(new(replaced.Name, SelectionScope, [], rows));
            if (goals?.HasExecutionRequests == true && selection.Direct.FirstOrDefault(t => FixtureTest(t) &&
                    !rows.Any(r => r.Project == projects[t.Assembly] && r.Method == t.FullyQualifiedName &&
                        r.Outcome == SelectedTestOutcome.Passed)) is { } unprovedFixture)
                return VerificationRoute.Gap(context, before ?? originalDiff,
                    new(unprovedFixture.FullyQualifiedName, unprovedFixture.FullyQualifiedName, projects[unprovedFixture.Assembly]),
                    AttemptFeedback.Create(attempt.Number, "test-impact", "missing-required-result",
                        $"Required fixture method '{unprovedFixture.FullyQualifiedName}' did not pass.", null, [])
                        with { RejectedProof = Describe(unprovedFixture) });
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
                    error, results = rows, ran, trimmed, unmappableListsRun, skipped = skipped.Count
                }, TaskTestVerificationEvidence.Json));
            }
            catch (Exception) when (failing) { /* Reporting must not hide the original failure. */ }
        }
    }

    /// <summary>One runner invocation for the selected tests of one assembly. Null when they all ran and passed.</summary>
    private async Task<AttemptFeedback?> RunAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, string tier,
        string assembly, string dll, IReadOnlyList<TestCase> selected, IReadOnlyList<TestCase> allInAssembly, DirectoryInfo dir,
        List<SelectedTestActual> rows, List<string> skipped, CancellationToken ct, string? project, Func<TestCase, ProofGap> describe)
    {
        var image = project is null ? null : TaskExecutionProof.FixtureImage(context, dll);
        var args = await TestImpactInputs.WriteInvocationAsync(dir, dll, selected, allInAssembly, "task", ct);
        var results = new DirectoryInfo(Path.Combine(dir.FullName, "results"));
        var command = replaced with { Name = $"{replaced.Name}.{tier}.{assembly}", Args = [.. args] };
        long? runnerMs = null;
        void Inspect(CommandResult process, IReadOnlyCollection<string> lines)
        {
            var files = results.GetFiles("*.trx", SearchOption.AllDirectories);
            var read = files.Select(f => SelectedTestTrx.Read(replaced.Name, [], f.FullName, captureProducer: project is not null, singleProducer: true)).ToArray();
            // This invocation targets exactly one DLL. A report cannot redirect its results to another producer.
            if (read.SelectMany(p => p.Actual).Any(r => r.CodeBase is { } path &&
                    (!Path.IsPathFullyQualified(path) || Path.GetFullPath(path) != dll)))
                throw new StepFailedException("test-impact", $"{command.Name}: reported test producer differs from the selected DLL.",
                    failureKind: "tool failure") { UntrustedTestResults = true, ReportProblem = "wrong producer: report conflicts with selected assembly" };
            // Separate reports cannot establish distinct executions when a display or ID is reused.
            var indexed = read.SelectMany((report, index) => report.Actual.Select(row => (Row: row, Report: index))).ToArray();
            static bool CrossReport<TKey>(IEnumerable<(TKey Key, int Report)> entries) =>
                entries.GroupBy(e => e.Key).Any(g => g.Select(e => e.Report).Distinct().Skip(1).Any());
            if (CrossReport(indexed.Select(x => ((x.Row.Method, x.Row.TestName), x.Report))) ||
                CrossReport(indexed.Select(x => (x.Row.TestId, x.Report))) ||
                CrossReport(indexed.Where(x => x.Row.ExecutionId is not null).Select(x => (x.Row.ExecutionId!.Value, x.Report))))
                throw new StepFailedException("test-impact", $"{command.Name}: conflicting test identity across reports.",
                    failureKind: "tool failure") { UntrustedTestResults = true, ReportProblem = "ambiguous test identity across reports" };
            runnerMs = RunnerMilliseconds(read, process.Duration);
            var actual = read.SelectMany(p => project is null ? p.Actual :
                p.Actual.Select(r => r with { CodeBase = dll })).ToList();
            if (context.Scope?.Task.Evidence?.FinalSuiteRepair is not null)
            {
                var requested = selected.Select(t => t.FullyQualifiedName).ToHashSet(StringComparer.Ordinal);
                var invokedDll = RepairTestMethod.RelativeDll(context.WorkingDirectory, dll);
                rows.AddRange(actual.Select(r => requested.Contains(r.Method) ? r with { SelectedDllPath = invokedDll } : r));
            }
            else
            {
                var methods = selected.Select(t => t.FullyQualifiedName).ToHashSet(StringComparer.Ordinal);
                rows.AddRange(actual.Select(r => methods.Contains(r.Method) ? r with { Project = project, FixtureImage = image } : r));
            }
            if (actual.Any(a => a.Outcome == SelectedTestOutcome.VerificationError))
                throw new StepFailedException("test-impact", $"{command.Name}: test results have ambiguous execution identity.",
                    failureKind: "tool failure")
                    { UntrustedTestResults = true, ReportProblem = "ambiguous test execution identity" };
            if (process.ExitCode != 0 && !process.TimedOut &&
                (actual.Any(a => a.Outcome == SelectedTestOutcome.Failed) || lines.Any(IsSourceDiagnostic)))
                return; // actionable code or assertion failure
            if (process.TimedOut || process.ExitCode != 0 || files.Length == 0 || read.Any(p => p.Error is not null))
                throw new StepFailedException("test-impact", $"{command.Name}: test runner did not produce trustworthy results. " +
                    (process.TimedOut ? "Timed out. " : "") +
                    (read.FirstOrDefault(p => p.Error is not null)?.Error ?? string.Join("\n", lines.TakeLast(6))), failureKind: "tool failure")
                    {
                        UntrustedTestResults = true,
                        ReportProblem = process.TimedOut || process.ExitCode != 0 ? null : SelectedTestTrx.ReportProblem(files.Length)
                    };
            if (actual.Any(a => a.Outcome == SelectedTestOutcome.Failed))
                throw new StepFailedException("test-impact", $"{command.Name}: a test failed although the runner reported success.",
                    failureKind: "tool failure");
            var reported = actual.Select(a => a.Method).ToHashSet(StringComparer.Ordinal);
            if (selected.FirstOrDefault(t => !reported.Contains(t.FullyQualifiedName)) is { } missing)
                throw new StepFailedException("test-impact", $"{command.Name}: selected test {missing.FullyQualifiedName} is absent from the results.",
                    failureKind: "tool failure")
                {
                    UntrustedTestResults = project is not null,
                    ReportProblem = "incomplete report; selected method not observed",
                    RejectedProof = project is null ? null : describe(missing),
                    // The report parsed but was incomplete. These rows are diagnostics only.
                    FailedSelection = new(replaced.Name, SelectionScope, [], rows)
                };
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
