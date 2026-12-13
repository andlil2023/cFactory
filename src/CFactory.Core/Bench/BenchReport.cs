using CFactory.Core.Metrics;

namespace CFactory.Core;

/// <summary>One item of a benchmark with what the report needs from its run. Result is null until known.</summary>
public sealed record BenchItemData(string CaseName, int Iteration, long RunId, RunState? RunState, string? Result, RunScorecard? Card);

/// <summary>
/// One case. PassAtK and PassPowK are null while the case is pending (not every item has a result). An error item
/// counts as not passed.
/// </summary>
public sealed record BenchCaseReport(string Name, int Items, int Done, int Passed, int Errors, bool Pending,
    bool? PassAtK, bool? PassPowK, double? MeanFirstPassYield, decimal? MeanCost, TimeSpan? MeanActive);

/// <summary>Shares cover the finished cases only; the cost covers every item.</summary>
public sealed record BenchTotals(int Cases, int FinishedCases, int PendingCases, int PassAtKCases, int PassPowKCases,
    double? PassAtKShare, double? PassPowKShare, int ErrorItems, decimal TotalCost);

public sealed record BenchConfigDifference(string Field, string? Value, string? Other);

/// <summary>The change of one case that is in both benchmarks: this benchmark against the other.</summary>
public sealed record BenchCaseChange(string Name, int Passed, int OtherPassed, int Items, int OtherItems,
    bool? PassAtK, bool? OtherPassAtK, bool? PassPowK, bool? OtherPassPowK, decimal? CostChange, TimeSpan? TimeChange);

/// <summary>The totals over the cases that are in both benchmarks and finished in both. Cost and time are sums of the case means.</summary>
public sealed record BenchTotalChange(int Cases, double? PassAtKShare, double? OtherPassAtKShare,
    double? PassPowKShare, double? OtherPassPowKShare, decimal Cost, decimal OtherCost, TimeSpan Time, TimeSpan OtherTime);

public sealed record BenchComparison(BenchReport Report, BenchReport Other, IReadOnlyList<BenchConfigDifference> Differences,
    IReadOnlyList<BenchCaseChange> Cases, IReadOnlyList<string> OnlyInReport, IReadOnlyList<string> OnlyInOther,
    BenchTotalChange Total);

public sealed record BenchReport(BenchRun Bench, BenchConfigSnapshot Config, IReadOnlyList<BenchItemData> Items,
    IReadOnlyList<BenchCaseReport> Cases, BenchTotals Totals)
{
    public static BenchReport Build(BenchRun bench, BenchConfigSnapshot config, IReadOnlyList<BenchItemData> items)
    {
        var cases = items.GroupBy(i => i.CaseName).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => CaseOf(g.Key, [.. g])).ToList();
        var finished = cases.Where(c => !c.Pending).ToList();
        var atK = finished.Count(c => c.PassAtK == true);
        var powK = finished.Count(c => c.PassPowK == true);
        var totals = new BenchTotals(cases.Count, finished.Count, cases.Count - finished.Count, atK, powK,
            Share(atK, finished.Count), Share(powK, finished.Count), items.Count(i => i.Result == BenchResults.Error),
            items.Sum(i => i.Card?.Cost ?? 0m));
        return new BenchReport(bench, config, items, cases, totals);
    }

    private static double? Share(int count, int of) => of == 0 ? null : (double)count / of;

    private static BenchCaseReport CaseOf(string name, List<BenchItemData> items)
    {
        var done = items.Count(i => i.Result is not null);
        var passed = items.Count(i => i.Result == BenchResults.Passed);
        var pending = done < items.Count;
        var yields = items.Select(i => i.Card?.FirstPassYield).Where(y => y.HasValue).Select(y => y!.Value).ToList();
        var costs = items.Select(i => i.Card?.Cost).Where(c => c.HasValue).Select(c => c!.Value).ToList();
        var times = items.Select(i => i.Card?.Active).Where(t => t.HasValue).Select(t => t!.Value).ToList();
        return new BenchCaseReport(name, items.Count, done, passed, items.Count(i => i.Result == BenchResults.Error), pending,
            pending ? null : passed >= 1, pending ? null : passed == items.Count,
            yields.Count == 0 ? null : yields.Average(),
            costs.Count == 0 ? null : costs.Average(),
            times.Count == 0 ? null : TimeSpan.FromTicks((long)times.Average(t => t.Ticks)));
    }

    /// <summary>Every configuration field that differs, in a stable order. Value is this benchmark's, Other the other's; null when absent.</summary>
    public static IReadOnlyList<BenchConfigDifference> ConfigDifferences(BenchConfigSnapshot a, BenchConfigSnapshot b)
    {
        var result = new List<BenchConfigDifference>();
        void Add(string field, string? x, string? y)
        {
            if (!string.Equals(x, y, StringComparison.Ordinal)) result.Add(new BenchConfigDifference(field, x, y));
        }

        Add("agentBackend", a.AgentBackend, b.AgentBackend);
        Add("provider", a.Provider, b.Provider);
        foreach (var role in a.Models.Keys.Union(b.Models.Keys).OrderBy(r => r, StringComparer.Ordinal))
            Add("model." + role, a.Models.GetValueOrDefault(role), b.Models.GetValueOrDefault(role));

        string? Describe(BenchReviewerSnapshot? r) => r is null ? null : $"{r.Model}, prompt {r.PromptFile ?? "(built-in)"}";
        foreach (var name in a.Reviewers.Select(r => r.Name).Union(b.Reviewers.Select(r => r.Name)).OrderBy(n => n, StringComparer.Ordinal))
            Add("reviewer." + name, Describe(a.Reviewers.FirstOrDefault(r => r.Name == name)),
                Describe(b.Reviewers.FirstOrDefault(r => r.Name == name)));

        Add("maxAttempts", a.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("maxVerifyRepairs", a.MaxVerifyRepairs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxVerifyRepairs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("maxTasks", a.MaxTasks.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxTasks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("maxReplans", a.MaxReplans.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxReplans.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("maxNewTasksPerReplan", a.MaxNewTasksPerReplan?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxNewTasksPerReplan?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("maxReplacedTasksPerRun", a.MaxReplacedTasksPerRun?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            b.MaxReplacedTasksPerRun?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("rulesHash", a.RulesHash, b.RulesHash);
        Add("version", a.Version, b.Version);
        return result;
    }

    /// <summary>This benchmark against the other. Cases that are in only one are listed, not compared.</summary>
    public BenchComparison Compare(BenchReport other)
    {
        var theirs = other.Cases.ToDictionary(c => c.Name);
        var common = Cases.Where(c => theirs.ContainsKey(c.Name)).ToList();

        var changes = common.Select(c =>
        {
            var o = theirs[c.Name];
            return new BenchCaseChange(c.Name, c.Passed, o.Passed, c.Items, o.Items, c.PassAtK, o.PassAtK, c.PassPowK,
                o.PassPowK, c.MeanCost - o.MeanCost, c.MeanActive - o.MeanActive);
        }).ToList();

        var both = common.Where(c => !c.Pending && !theirs[c.Name].Pending).ToList();
        var others = both.Select(c => theirs[c.Name]).ToList();
        var total = new BenchTotalChange(both.Count,
            Share(both.Count(c => c.PassAtK == true), both.Count), Share(others.Count(c => c.PassAtK == true), others.Count),
            Share(both.Count(c => c.PassPowK == true), both.Count), Share(others.Count(c => c.PassPowK == true), others.Count),
            both.Sum(c => c.MeanCost ?? 0m), others.Sum(c => c.MeanCost ?? 0m),
            TimeSpan.FromTicks(both.Sum(c => c.MeanActive?.Ticks ?? 0)),
            TimeSpan.FromTicks(others.Sum(c => c.MeanActive?.Ticks ?? 0)));

        var mine = Cases.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return new BenchComparison(this, other, ConfigDifferences(Config, other.Config), changes,
            [.. Cases.Where(c => !theirs.ContainsKey(c.Name)).Select(c => c.Name)],
            [.. other.Cases.Where(c => !mine.Contains(c.Name)).Select(c => c.Name)], total);
    }
}
