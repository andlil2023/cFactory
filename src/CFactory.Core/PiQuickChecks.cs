using System.Diagnostics;
using System.Text.RegularExpressions;
using CFactory.Core.TestImpact;

namespace CFactory.Core;

/// <summary>Trusted repository configuration, not model-supplied command arguments.</summary>
public sealed record PiQuickCheck(string Project, string Operation = "build", string? Filter = null);

public sealed class PiQuickChecks(IReadOnlyDictionary<string, PiQuickCheck> checks, IWorkspaceProvider workspaces,
    ICommandRunner commands, int maxCalls = RepoConfig.DefaultPiQuickCheckMaxCalls, TestImpactConfig? testImpact = null)
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromSeconds(90);

    public IReadOnlyList<string> Names { get; } = checks.Keys.ToArray();
    public IReadOnlyList<string> ChangedTestNames { get; } = checks.Where(c => c.Value.Operation == "changed-tests").Select(c => c.Key).ToArray();

    public static bool Valid(string name, PiQuickCheck c) => Regex.IsMatch(name, @"\A[a-zA-Z0-9_-]{1,64}\z") &&
        c.Project is { Length: > 0 and <= 256 } && Regex.IsMatch(c.Project, @"\A(?:[A-Za-z0-9_][A-Za-z0-9_. -]*/)*[A-Za-z0-9_][A-Za-z0-9_. -]*\.csproj\z") &&
        (c.Operation is "build" or "changed-tests" && c.Filter is null || c.Operation == "test" && !string.IsNullOrWhiteSpace(c.Filter) && c.Filter.Length <= 256);

    // A new budget per implementation attempt. These calls never create or replace authoritative VerifyResults.
    public Func<string, string?, CancellationToken, Task<string>> Bind(Workspace workspace)
    {
        var tracked = BindTracked(workspace);
        return (name, filter, ct) => tracked(name, filter, null, ct);
    }

    // The changes argument is unused: changed-tests reads the worktree diff, not the worker's edit list.
    public TrackedQuickCheck BindTracked(Workspace workspace) => BindTracked(workspace, null);

    internal TrackedQuickCheck BindTracked(Workspace workspace, QuickCheckHistory? history)
    {
        const string exhausted = "Denied: no more quick checks are available this attempt. Continue any needed implementation and test edits with the available file tools. Configured authoritative factory verification and review still follow under the normal attempt rules.";
        int calls = 0;
        return async (name, filterOverride, changes, ct) =>
        {
            if (!checks.TryGetValue(name, out var check) || !Valid(name, check)) return "Denied: unknown quick check.";
            if (filterOverride is not null && (check.Operation != "test" || filterOverride.Length > 256 ||
                !Regex.IsMatch(filterOverride, @"\AFullyQualifiedName[~=][A-Za-z0-9._]+\z")))
                return "Denied: filters are only allowed on test checks and must select one FullyQualifiedName.";
            var changedTests = check.Operation == "changed-tests";
            if (changedTests && testImpact is null) return $"{name}: not run: testImpact is not configured for this repository.";

            if (Volatile.Read(ref calls) >= maxCalls) return exhausted;
            await workspaces.VerifyAsync(workspace, ct);
            ct.ThrowIfCancellationRequested();
            // Competing valid calls may have used the last slot during workspace validation.
            int used;
            do
            {
                used = Volatile.Read(ref calls);
                if (used >= maxCalls) return exhausted;
            } while (Interlocked.CompareExchange(ref calls, used + 1, used) != used);

            var sequence = history?.Started() ?? 0;
            var filter = filterOverride ?? check.Filter;
            var operation = changedTests ? "build" : check.Operation;
            var args = new List<string> { operation, "./" + check.Project, "--nologo", "--disable-build-servers" };
            if (filter is not null) args.AddRange(["--filter", filter]);
            var tail = new Queue<string>();
            var clock = Stopwatch.StartNew();
            DirectoryInfo? directory = null;
            try
            {
                async Task<CommandResult> RunAsync(IReadOnlyList<string> arguments)
                {
                    tail.Clear();
                    return await commands.RunAsync(new CommandRequest("dotnet", arguments, workspace.Path, CommandLimit, RequireDirectExecutable: true), line =>
                    {
                        if (tail.Count == 80) tail.Dequeue();
                        tail.Enqueue(line.Length <= 500 ? line : line[..500]);
                        return Task.CompletedTask;
                    }, ct);
                }

                string Report(CommandResult result, string? shownFilter, string? testStatus = null)
                {
                    var status = testStatus ?? result.ExitCode switch { 0 => "passed", null => "timed out", _ => $"failed (exit {result.ExitCode})" };
                    // JSON strings keep trusted configured filters reversible and on one log line.
                    var summary = $"{name}: {status} in {clock.Elapsed.TotalSeconds:F0}s (exploratory, non-authoritative; project={System.Text.Json.JsonSerializer.Serialize(check.Project)}; operation={check.Operation}" +
                        (shownFilter is null ? ")" : $"; filter={System.Text.Json.JsonSerializer.Serialize(shownFilter)})");
                    if (result.ExitCode != 0 || testStatus?.StartsWith("failed", StringComparison.Ordinal) == true)
                        history?.Failed(sequence, name, result.ExitCode, tail);
                    if (result.ExitCode == 0) return summary;
                    var lines = tail.ToArray();
                    var digest = VerifyOutputDigest.Build(lines, workspace.Path, 3000) ?? string.Join('\n', lines.TakeLast(6));
                    return summary + "\n" + digest;
                }

                var result = await RunAsync(args);
                if (!changedTests || result.ExitCode != 0) return Report(result, filter);

                // The build passed: run the tests that reference the changed members, in this project's test assembly only.
                await workspaces.VerifyAsync(workspace, ct);
                var selected = await SelectDirectAsync(workspace, check.Project, ct);
                if (selected.Reason is { } reason) return $"{name}: not run: {reason}";
                directory = Directory.CreateTempSubdirectory("cf-quick-tests-");
                filter = SelectionFilter.Expression(selected.Tests!, selected.AllInAssembly!);
                var testArgs = await TestImpactInputs.WriteInvocationAsync(directory, selected.Dll!, selected.Tests!, selected.AllInAssembly!, "quick", ct);
                var testResult = await RunAsync(testArgs);
                if (testResult.ExitCode is null) return Report(testResult, filter);
                // The exit code alone does not show that the selected tests ran: count them in the TRX.
                var names = selected.Tests!.Select(t => t.FullyQualifiedName).ToHashSet(StringComparer.Ordinal);
                var rows = new DirectoryInfo(Path.Combine(directory.FullName, "results")).GetFiles("*.trx", SearchOption.AllDirectories)
                    .SelectMany(f => SelectedTestTrx.Read(check.Project, [], f.FullName).Actual)
                    .Where(r => names.Contains(r.Method)).ToList();
                var failedTests = rows.Where(r => r.Outcome == SelectedTestOutcome.Failed).Select(r => r.Method).Distinct(StringComparer.Ordinal).ToList();
                if (failedTests.Count > 0)
                    return Report(testResult, filter, $"failed (exit {testResult.ExitCode}; failed tests: {string.Join(", ", failedTests.Take(10))})");
                if (testResult.ExitCode != 0) return Report(testResult, filter);
                var ran = rows.Count(r => r.Outcome == SelectedTestOutcome.Passed);
                if (ran == 0) return $"{name}: not run: no selected test executed";
                return Report(testResult, filter, $"passed (ran {ran}, skipped {rows.Count(r => r.Outcome == SelectedTestOutcome.Skipped)})");
            }
            catch (CommandStartException)
            {
                // No process started, so return the reserved slot to this attempt.
                Interlocked.Decrement(ref calls);
                return $"{name}: could not start dotnet.";
            }
            catch (StepFailedException ex)
            {
                return $"{name}: not run: {ex.Message}";
            }
            finally
            {
                try { directory?.Delete(recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* A busy logger must not override the result. */ }
            }
        };
    }

    private sealed record DirectSelection(string? Reason, string? Dll = null, IReadOnlyList<TestCase>? Tests = null,
        IReadOnlyList<TestCase>? AllInAssembly = null);

    /// <summary>The Direct tier restricted to the test assembly named like the project. Never widens: a missing input means no tests.</summary>
    private async Task<DirectSelection> SelectDirectAsync(Workspace workspace, string project, CancellationToken ct)
    {
        const string none = "no tests reach your changes yet.";
        var resolved = RepositoryAssemblies.Resolve(workspace.Path, testImpact!.TestAssemblies);
        var assembly = resolved.ProjectAssemblyNames.TryGetValue(project, out var name) ? name : Path.GetFileNameWithoutExtension(project);
        var dlls = TestImpactInputs.TestAssembliesByName(resolved);
        if (!dlls.TryGetValue(assembly, out var dll)) return new($"no built test assembly {assembly}.dll matches testImpact.testAssemblies.");
        var map = TestImpactInputs.ReadMap(dlls.Values, resolved.ProductionAssemblies);
        var readCurrent = TestImpactInputs.ReadCurrent(workspace.Path);
        var changes = ChangedMembers.From(await workspaces.DiffAsync(workspace, ct), readCurrent);
        var selection = TestSelector.Select(map, new SelectionRequest(changes, resolved.ProjectFiles, [], readCurrent, []));
        var direct = selection.Direct.Where(t => string.Equals(t.Assembly, assembly, StringComparison.OrdinalIgnoreCase)).ToArray();
        return direct.Length == 0
            ? new(none)
            : new(null, dll, direct, map.Tests.Where(t => string.Equals(t.Assembly, assembly, StringComparison.OrdinalIgnoreCase)).ToArray());
    }
}
