using CFactory.Core.Metrics;

namespace CFactory.Core;

/// <summary>A benchmark that cannot be started; the message says why.</summary>
public sealed class BenchStartException(string message) : Exception(message);

public sealed record BenchStarted(BenchRun Bench, int RunsQueued);

public sealed record BenchSummary(BenchRun Bench, int ItemsDone, int ItemsTotal);

/// <summary>
/// Queues, reads and stops benchmarks. runs is needed to read and stop them; stopRun asks the scheduler to stop one
/// run and says whether it did.
/// </summary>
public sealed class BenchService(IBenchStore store, FactoryConfig config, IWorkspaceProvider workspaces,
    string stateDirectory, Action? wake = null, string? version = null, IRunStore? runs = null,
    Func<long, Task<bool>>? stopRun = null)
{
    public const int DefaultK = 3;

    private IRunStore Runs => runs ?? throw new InvalidOperationException("The benchmark service has no run store.");

    /// <summary>
    /// Fills in what is derived: an item whose run ended in any state but Succeeded is failed, and the benchmark is
    /// finished once every item has a result. A Succeeded run gets its result from the grader.
    /// </summary>
    public async Task<IReadOnlyList<BenchItem>> RefreshAsync(BenchRun bench)
    {
        var items = await store.ListBenchItemsAsync(bench.Id);
        var changed = false;
        foreach (var item in items.Where(i => i.Result is null))
        {
            var run = await Runs.GetRunAsync(item.RunId);
            if (run?.State is RunState.Failed or RunState.Stopped or RunState.NeedsClarification)
            {
                await store.SetBenchItemResultAsync(item.BenchId, item.CaseName, item.Iteration, BenchResults.Failed, null);
                changed = true;
            }
        }
        if (changed) items = await store.ListBenchItemsAsync(bench.Id);
        if (bench.FinishedAt is null && items.Count > 0 && items.All(i => i.Result is not null))
            await store.SetBenchFinishedAsync(bench.Id);
        return items;
    }

    public async Task<IReadOnlyList<BenchSummary>> ListAsync()
    {
        var result = new List<BenchSummary>();
        foreach (var listed in await store.ListBenchesAsync())
        {
            var items = await RefreshAsync(listed);
            var bench = await store.GetBenchAsync(listed.Id) ?? listed;
            result.Add(new BenchSummary(bench, items.Count(i => i.Result is not null), items.Count));
        }
        return result;
    }

    /// <summary>The report of a benchmark with its stored configuration; null when it does not exist.</summary>
    public async Task<BenchReport?> GetReportAsync(long id)
    {
        if (await store.GetBenchAsync(id) is not { } bench) return null;
        var items = await RefreshAsync(bench);
        bench = await store.GetBenchAsync(id) ?? bench;
        var data = new List<BenchItemData>();
        foreach (var item in items)
        {
            var run = await Runs.GetRunAsync(item.RunId);
            RunScorecard? card = run is null ? null : RunScorecard.Compute(await RunMetricsData.LoadAsync(Runs, run));
            data.Add(new BenchItemData(item.CaseName, item.Iteration, item.RunId, run?.State, item.Result, card));
        }
        return BenchReport.Build(bench, BenchConfigSnapshot.FromJson(bench.ConfigJson), data);
    }

    /// <summary>This benchmark against another; null when either does not exist.</summary>
    public async Task<BenchComparison?> CompareAsync(long id, long otherId)
    {
        if (await GetReportAsync(id) is not { } report || await GetReportAsync(otherId) is not { } other) return null;
        return report.Compare(other);
    }

    /// <summary>Stops the queued and running runs of this benchmark only. Returns how many stops were accepted; null when it does not exist.</summary>
    public async Task<int?> StopAsync(long id)
    {
        if (await store.GetBenchAsync(id) is null) return null;
        var stop = stopRun ?? throw new InvalidOperationException("The benchmark service cannot stop runs.");
        var stopped = 0;
        foreach (var item in await store.ListBenchItemsAsync(id))
        {
            var run = await Runs.GetRunAsync(item.RunId);
            if (run?.State is RunState.Queued or RunState.Running or RunState.Paused or RunState.ReviewFailed
                && await stop(run.Id))
                stopped++;
        }
        return stopped;
    }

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
                specs.Add(new BenchRunSpec(c.Name, i, c.Title, PbiSnapshot.Create(c.PbiText), c.Repo, repo.Path, c.BaseCommit,
                    config.AgentBackend, config.HostingFor(repo), GitHubRepository.Parse(repo.GitHubRepository)?.Slug,
                    (repo.FinalVerification || repo.TestImpact is not null) && repo.Verify.Count > 0 ? repo.Verify : null));
        }

        var configJson = BenchConfigSnapshot.Capture(config, stateDirectory, version).ToJson();
        var cleanLabel = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        var bench = await store.CreateBenchAsync(cleanLabel, count, configJson, specs);
        wake?.Invoke();
        return new BenchStarted(bench, specs.Count);
    }
}
