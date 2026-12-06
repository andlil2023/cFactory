namespace CFactory.Core;

/// <summary>Opt-in selection capability. Targets are trusted, already-built project/framework mappings;
/// callers must keep assemblies, adapters and settings unchanged through discovery and execution.
/// Does not build, mutate the task workflow, or promote quick checks to verification evidence.</summary>
public sealed class SelectedTestExecutor(
    ICommandRunner runner,
    Func<SelectedTestDiscoveryTarget, string, Task<SelectedTestDiscoveryResult>>? discover = null)
{
    public async Task<SelectedTestSelectionEvidence> ExecuteAsync(IReadOnlyList<SelectedTest> selection,
        IReadOnlyDictionary<string, SelectedTestDiscoveryTarget> targets, string resultsRoot,
        TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(targets);
        if (selection.Count == 0) return new([]);
        // Validate the entire selection before any discovery or command is dispatched.
        if (selection.Any(r => !targets.ContainsKey(r.Project) || !IsMethod(r.Method) ||
            (r.CaseName is not null && string.IsNullOrWhiteSpace(r.CaseName))))
            return new(selection.GroupBy(r => r.Project).Select(g => Error(g.Key, g.ToArray(),
                "Unknown project or unsupported test identity; no commands dispatched.")).ToArray());

        var evidence = new List<SelectedTestProjectEvidence>();
        foreach (var group in selection.GroupBy(r => r.Project))
        {
            ct.ThrowIfCancellationRequested();
            var requests = group.ToArray();
            var target = targets[group.Key];
            var methods = requests.Select(r => r.Method).Distinct(StringComparer.Ordinal).ToArray();
            var filter = string.Join('|', methods.Select(m => "FullyQualifiedName=" + m));
            var directory = Path.Combine(Path.GetFullPath(resultsRoot), Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(directory);
                var settings = Path.Combine(directory, "selection.runsettings");
                await File.WriteAllTextAsync(settings, target.RunSettings, ct);
                // Validate invocation before discovery, so refused configurations dispatch nothing.
                if (!SelectedTestInvocation.TryBuild(target, filter, settings, directory, "results.trx", timeout,
                    out var command, out var error))
                {
                    evidence.Add(Error(group.Key, requests, error!));
                    continue;
                }
                var found = await (discover ?? new SelectedTestDiscovery().DiscoverAsync)(target, filter);
                if (!found.Completed || found.Error is not null || found.Target != target || found.Filter != filter ||
                    found.Tests.Any(t => !methods.Contains(t.Method, StringComparer.Ordinal)))
                {
                    evidence.Add(Error(group.Key, requests, found.Error ?? "Discovery could not prove an isolated selection."));
                    continue;
                }
                // A zero or partial discovery is safe to execute: reconciliation must expose missing requests.
                var process = await runner.RunAsync(command!, _ => Task.CompletedTask, ct);
                var result = SelectedTestTrx.Read(group.Key, requests, Path.Combine(directory, "results.trx"));
                if (process.TimedOut || process.ExitCode is null ||
                    (process.ExitCode != 0 && !result.Actual.Any(a => a.Outcome == SelectedTestOutcome.Failed)))
                    result = result with { Error = "Test process did not complete successfully." };
                if (result.Actual.Any(a => !methods.Contains(a.Method, StringComparer.Ordinal)))
                    result = result with { Error = "Results contain an unrequested method." };
                evidence.Add(result);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CommandStartException)
            {
                evidence.Add(Error(group.Key, requests, ex.Message));
            }
        }
        return new(evidence);
    }

    private static bool IsMethod(string method) => !string.IsNullOrWhiteSpace(method) &&
        method.Contains('.') && method.Split('.').All(part => part.Length > 0 &&
            (char.IsAsciiLetter(part[0]) || part[0] == '_') &&
            part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));

    private static SelectedTestProjectEvidence Error(string project, IReadOnlyList<SelectedTest> requests, string error) =>
        new(project, requests.Select(r => new SelectedTestEvidence(r, SelectedTestOutcome.VerificationError, [])).ToArray(), [], error);
}
