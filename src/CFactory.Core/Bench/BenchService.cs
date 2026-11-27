namespace CFactory.Core;

/// <summary>A benchmark that cannot be started; the message says why.</summary>
public sealed class BenchStartException(string message) : Exception(message);

public sealed record BenchStarted(BenchRun Bench, int RunsQueued);

public sealed class BenchService(IBenchStore store, FactoryConfig config, IWorkspaceProvider workspaces,
    string stateDirectory, Action? wake = null, string? version = null)
{
    public const int DefaultK = 3;

    /// <summary>
    /// Validates the selected cases (all when none are named), stores the benchmark with its runs and items, and wakes the
    /// scheduler. Nothing is queued when anything is refused.
    /// </summary>
    public async Task<BenchStarted> StartAsync(IReadOnlyList<string>? caseNames, int? k, string? label, CancellationToken ct)
    {
        var count = k ?? DefaultK;
        if (count < 1) throw new BenchStartException("k must be at least 1.");

        var load = await BenchCases.LoadAsync(config.ResolveBenchPath(stateDirectory), config, workspaces, ct);
        var names = (caseNames ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim())
            .Distinct(StringComparer.Ordinal).ToList();

        List<BenchCase> selected;
        if (names.Count == 0)
        {
            if (load.Problems.Count > 0)
                throw new BenchStartException(string.Join("\n", load.Problems.Select(p => $"Malformed: {p.Case}: {p.Reason}")));
            if (load.Cases.Count == 0) throw new BenchStartException("There are no benchmark cases.");
            selected = [.. load.Cases];
        }
        else
        {
            selected = [];
            var refused = new List<string>();
            foreach (var name in names)
            {
                var problems = load.Problems.Where(p => p.Case == name).ToList();
                if (problems.Count > 0)
                    refused.AddRange(problems.Select(p => $"Malformed: {p.Case}: {p.Reason}"));
                else if (load.Cases.FirstOrDefault(c => c.Name == name) is { } found)
                    selected.Add(found);
                else
                    refused.Add($"Unknown case '{name}'.");
            }
            if (refused.Count > 0) throw new BenchStartException(string.Join("\n", refused));
        }

        var specs = new List<BenchRunSpec>();
        foreach (var c in selected.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            if (!config.TryGetRepo(c.Repo, out _, out var repo))
                throw new BenchStartException($"Malformed: {c.Name}: repository '{c.Repo}' is not configured");
            for (var i = 1; i <= count; i++)
                specs.Add(new BenchRunSpec(c.Name, i, c.Title, PbiSnapshot.Create(c.PbiText), c.Repo, repo.Path, c.BaseCommit));
        }

        var configJson = BenchConfigSnapshot.Capture(config, stateDirectory, version).ToJson();
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        var bench = await store.CreateBenchAsync(cleanLabel, count, configJson, specs);
        wake?.Invoke();
        return new BenchStarted(bench, specs.Count);
    }
}
