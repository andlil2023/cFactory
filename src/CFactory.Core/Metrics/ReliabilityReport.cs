using System.Globalization;

namespace CFactory.Core.Metrics;

/// <summary>One selected repository run and its marker, read together before loading evidence.</summary>
public sealed record ReliabilityRun(Run Run, bool Reported)
{
    public DateOnly FinishDay => DateOnly.FromDateTime(Run.FinishedAt!.Value.UtcDateTime);
}

/// <summary>Optional reporting read capability; does not change the execution store contract.</summary>
public interface IReliabilityReader
{
    /// <summary>Returns each matching finished repository run once, without loading task or execution detail.</summary>
    Task<IReadOnlyList<ReliabilityRun>> SelectReliabilityRunsAsync(MetricsFilter filter);

    /// <summary>Loads scorecard inputs for a selected run, without reading its execution output.</summary>
    Task<RunMetricsData> LoadReliabilityMetricsAsync(ReliabilityRun run);
}

public sealed record ReliabilityOutcomes(int Succeeded, int Failed, int Stopped, int NeedsClarification, int Reported)
{
    public int Runs => Succeeded + Failed + Stopped + NeedsClarification;
    public int SuccessDenominator => Succeeded + Failed;
    public double? SuccessRate => SuccessDenominator == 0 ? null : (double)Succeeded / SuccessDenominator;
}

public sealed record ReliabilityWeek(int IsoYear, int IsoWeek, ReliabilityOutcomes Outcomes);

public sealed record ReliabilityWeekSeries(DateOnly? FirstMonday, DateOnly? LastMonday, IReadOnlyList<ReliabilityWeek> Populated);

public sealed record ReliabilityReport(ReliabilityOutcomes Total, ReliabilityWeekSeries WeekSeries, MetricsReport Legacy)
{
    public static async Task<ReliabilityReport> LoadAsync(IReliabilityReader reader, MetricsFilter filter)
    {
        if (filter.Since > filter.Until) throw new ArgumentException("Since must not be after until.", nameof(filter));
        var selected = await reader.SelectReliabilityRunsAsync(filter);
        var legacyData = new List<RunMetricsData>(selected.Count);
        foreach (var run in selected)
            legacyData.Add(await reader.LoadReliabilityMetricsAsync(run));

        return new(Count(selected), WeeksFor(selected, filter), FactoryMetrics.ComputeSelected(legacyData));
    }

    private static ReliabilityWeekSeries WeeksFor(IReadOnlyList<ReliabilityRun> runs, MetricsFilter filter)
    {
        if (runs.Count == 0 && (filter.Since is null || filter.Until is null)) return new(null, null, []);
        var first = filter.Since ?? runs.Min(r => r.FinishDay);
        var last = filter.Until ?? runs.Max(r => r.FinishDay);
        var populated = runs.GroupBy(r => Monday(r.FinishDay)).OrderBy(g => g.Key).Select(g =>
        {
            var monday = DateOnly.FromDayNumber(g.Key).ToDateTime(TimeOnly.MinValue);
            return new ReliabilityWeek(ISOWeek.GetYear(monday), ISOWeek.GetWeekOfYear(monday), Count(g));
        }).ToList();
        return new(DateOnly.FromDayNumber(Monday(first)), DateOnly.FromDayNumber(Monday(last)), populated);
    }

    private static int Monday(DateOnly day) => day.DayNumber - ((int)day.DayOfWeek + 6) % 7;

    private static ReliabilityOutcomes Count(IEnumerable<ReliabilityRun> runs)
    {
        int succeeded = 0, failed = 0, stopped = 0, needsClarification = 0, reported = 0;
        foreach (var run in runs)
        {
            switch (run.Run.State)
            {
                case RunState.Succeeded: succeeded++; break;
                case RunState.Failed: failed++; break;
                case RunState.Stopped: stopped++; break;
                case RunState.NeedsClarification: needsClarification++; break;
            }
            if (run.Reported) reported++;
        }
        return new(succeeded, failed, stopped, needsClarification, reported);
    }
}
