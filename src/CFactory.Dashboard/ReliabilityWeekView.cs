using System.Globalization;
using CFactory.Contracts;

namespace CFactory.Dashboard;

/// <summary>Index populated bins once; materialize only the visible page of the (possibly very long) week spine.</summary>
public sealed class ReliabilityWeekView(ReliabilityLinkReportDto report)
{
    private static readonly ReliabilityRateDto EmptyRuns = new(null, 0, 0, "runs", 0);
    private static readonly ReliabilityRateDto EmptyTasks = new(null, 0, 0, "started tasks", 0);
    private static readonly ReliabilityTaskRatesDto EmptyRates = new(EmptyTasks, EmptyTasks);
    private readonly Dictionary<(int, int), ReliabilityWeekDto> _bins = report.PopulatedWeeks.ToDictionary(w => (w.IsoYear, w.IsoWeek));

    public int Count { get; } = report.FirstMonday is { } first && report.LastMonday is { } last
        ? (last.DayNumber - first.DayNumber) / 7 + 1 : 0;
    public int OutcomeScale { get; } = Math.Max(1, report.PopulatedWeeks.Select(w => w.Outcomes.Runs).DefaultIfEmpty().Max());
    public double AttemptScale { get; } = Math.Max(1, report.PopulatedWeeks.Select(w => Math.Max(
        w.TaskMetrics.AllStartedTasks.AttemptsPerStartedTask.Value ?? 0,
        w.TaskMetrics.FinalReviewFixTasks.AttemptsPerStartedTask.Value ?? 0)).DefaultIfEmpty().Max());

    public IEnumerable<ReliabilityWeekDto> Slice(int offset, int size)
    {
        if (report.FirstMonday is not { } first) yield break;
        for (var index = offset; index < Math.Min(offset + size, Count); index++)
        {
            var monday = first.AddDays(index * 7).ToDateTime(TimeOnly.MinValue);
            var (year, week) = (ISOWeek.GetYear(monday), ISOWeek.GetWeekOfYear(monday));
            yield return _bins.TryGetValue((year, week), out var bin) ? bin : new(year, week,
                new(0, 0, 0, 0, 0, 0, EmptyRuns), new(EmptyRates, EmptyRates, 0));
        }
    }
}
