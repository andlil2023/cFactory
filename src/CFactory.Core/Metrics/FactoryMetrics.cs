using System.Globalization;

namespace CFactory.Core.Metrics;

/// <summary>A figure: Value is null when unknown. BasedOn runs went into it, LeftOut runs were left out for an unknown value.</summary>
public sealed record Figure<T>(T? Value, int BasedOn, int LeftOut) where T : struct
{
    public RateTerms? Terms { get; init; }
}

public sealed record RateTerms(decimal Numerator, long Denominator, string Unit, int Scale = 1);

/// <summary>Since and Until are inclusive UTC dates of finished_at.</summary>
public sealed record MetricsFilter(string? Repo = null, string? Model = null, DateOnly? Since = null, DateOnly? Until = null,
    bool IncludeBench = false);

public sealed record CauseCount(string Cause, int Count);

public sealed record MetricsFigures(
    int Runs,
    int Succeeded,
    int Failed,
    int Stopped,
    int NeedsClarification,
    Figure<double> SuccessRate,
    Figure<double> FirstPassYield,
    Figure<double> AttemptsPerCommittedTask,
    Figure<double> InterventionsPerRun,
    Figure<double> RunsWithoutIntervention,
    Figure<decimal> CostPerSucceededRun,
    Figure<double> TokensPerSucceededRun,
    Figure<decimal> CostPer100ChangedLines,
    Figure<TimeSpan> ActiveTimeMedian,
    Figure<TimeSpan> ActiveTimeP90,
    IReadOnlyList<CauseCount> TopRejectionCauses,
    int PrCompleted = 0,
    int PrAbandoned = 0,
    int PrActive = 0,
    Figure<double>? PrYield = null,
    Figure<double>? MergedAsIsRate = null,
    Figure<double>? HumanLinesShare = null,
    Figure<TimeSpan>? TimeToMergeMedian = null,
    Figure<TimeSpan>? TimeToMergeP90 = null,
    Figure<double>? PossibleRevertRate = null);

public sealed record WeekMetrics(int IsoYear, int IsoWeek, MetricsFigures Figures)
{
    public string Label => string.Create(CultureInfo.InvariantCulture, $"{IsoYear}-W{IsoWeek:00}");
}

public sealed record MetricsReport(MetricsFigures Total, IReadOnlyList<WeekMetrics> Weeks);

public static class FactoryMetrics
{
    public static bool IsFinishedRepositoryRun(Run run) =>
        run.Repo is not null
        && run.State is RunState.Succeeded or RunState.Failed or RunState.Stopped or RunState.NeedsClarification;

    public static bool Matches(RunMetricsData data, MetricsFilter filter)
    {
        var run = data.Run;
        if (!IsFinishedRepositoryRun(run) || run.FinishedAt is null) return false;
        if (run.BenchId is not null && !filter.IncludeBench) return false;
        if (filter.Repo is not null && run.Repo != filter.Repo) return false;
        if (filter.Model is not null && data.ImplementModel != filter.Model) return false;
        var day = DateOnly.FromDateTime(run.FinishedAt.Value.UtcDateTime);
        if (filter.Since is { } since && day < since) return false;
        if (filter.Until is { } until && day > until) return false;
        return true;
    }

    public static MetricsReport Compute(IEnumerable<RunMetricsData> runs, MetricsFilter? filter = null)
    {
        filter ??= new MetricsFilter();
        return ComputeSelected(runs.Where(r => Matches(r, filter)).ToList());
    }

    internal static MetricsReport ComputeSelected(IEnumerable<RunMetricsData> runs)
    {
        var cards = runs.Select(r => (Day: DateOnly.FromDateTime(r.Run.FinishedAt!.Value.UtcDateTime),
            Card: RunScorecard.Compute(r))).ToList();

        var weeks = cards
            .GroupBy(c => (Year: System.Globalization.ISOWeek.GetYear(c.Day.ToDateTime(TimeOnly.MinValue)),
                Week: System.Globalization.ISOWeek.GetWeekOfYear(c.Day.ToDateTime(TimeOnly.MinValue))))
            .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Week)
            .Select(g => new WeekMetrics(g.Key.Year, g.Key.Week, Figures(g.Select(c => c.Card).ToList())))
            .ToList();

        return new MetricsReport(Figures(cards.Select(c => c.Card).ToList()), weeks);
    }

    public static MetricsFigures Figures(IReadOnlyList<RunScorecard> cards)
    {
        var succeeded = cards.Where(c => c.Outcome == ScorecardOutcome.Succeeded).ToList();
        var failed = cards.Count(c => c.Outcome == ScorecardOutcome.Failed);

        // First-pass yield and attempts: runs with committed tasks; a run whose attempt counts are not all known is left out.
        var withTasks = cards.Where(c => c.CommittedTasks > 0).ToList();
        var taskRuns = withTasks.Where(c => c.AttemptKnownTasks == c.CommittedTasks).ToList();
        var taskLeftOut = withTasks.Count - taskRuns.Count;
        var committed = taskRuns.Sum(c => c.CommittedTasks);
        var firstPass = Rate(taskRuns.Sum(c => (long)c.FirstPassTasks), committed, "committed tasks", taskRuns.Count, taskLeftOut);
        var attempts = Rate(taskRuns.Sum(c => (long)c.AttemptsTotal), committed, "committed tasks", taskRuns.Count, taskLeftOut);

        // Interventions: runs recorded before metrics only have the derivable ones, so they are left out.
        var recorded = cards.Where(c => !c.InterventionsPartial).ToList();
        var interventionsPerRun = Rate(recorded.Sum(c => (long)c.InterventionCount), recorded.Count, "runs",
            recorded.Count, cards.Count - recorded.Count);
        var succeededRecorded = succeeded.Where(c => !c.InterventionsPartial).ToList();
        var withoutIntervention = Rate(succeededRecorded.Count(c => c.InterventionCount == 0), succeededRecorded.Count,
            "succeeded runs", succeededRecorded.Count, succeeded.Count - succeededRecorded.Count);

        // Cost and tokens: all finished runs in the numerator, Succeeded runs in the denominator. A run with an
        // unknown cost is left out of both.
        var costKnown = cards.Where(c => c.Cost is not null).ToList();
        var costLeftOut = cards.Count - costKnown.Count;
        var succeededCostKnown = costKnown.Count(c => c.Outcome == ScorecardOutcome.Succeeded);
        var costPerRun = CostRate(costKnown.Sum(c => c.Cost!.Value), succeededCostKnown, "succeeded runs", costKnown.Count, costLeftOut);

        var tokensKnown = cards.Where(c => c.TotalUsage.TotalTokens is not null).ToList();
        var tokensLeftOut = cards.Count - tokensKnown.Count;
        var succeededTokensKnown = tokensKnown.Count(c => c.Outcome == ScorecardOutcome.Succeeded);
        var tokensPerRun = Rate(tokensKnown.Sum(c => (long)c.TotalUsage.TotalTokens!.Value), succeededTokensKnown,
            "succeeded runs", tokensKnown.Count, tokensLeftOut);

        // Cost per 100 changed lines: a Succeeded run needs both cost and lines; other runs only need cost.
        var perLines = cards.Where(c => c.Cost is not null
            && (c.Outcome != ScorecardOutcome.Succeeded || (c.LinesAdded is not null && c.LinesRemoved is not null))).ToList();
        var lines = perLines.Where(c => c.Outcome == ScorecardOutcome.Succeeded)
            .Sum(c => (long)c.LinesAdded!.Value + c.LinesRemoved!.Value);
        var perLinesLeftOut = cards.Count - perLines.Count;
        var costPer100 = CostRate(perLines.Sum(c => c.Cost!.Value), lines, "changed lines", perLines.Count, perLinesLeftOut, 100);

        // Active time of Succeeded runs.
        var active = succeeded.Where(c => c.Active is not null).Select(c => c.Active!.Value).OrderBy(t => t).ToList();
        var activeLeftOut = succeeded.Count - active.Count;
        var median = active.Count == 0 ? Unknown<TimeSpan>(0, activeLeftOut)
            : new Figure<TimeSpan>(Median(active), active.Count, activeLeftOut);
        var p90 = active.Count == 0 ? Unknown<TimeSpan>(0, activeLeftOut)
            : new Figure<TimeSpan>(active[(int)Math.Ceiling(0.9 * active.Count) - 1], active.Count, activeLeftOut);

        var causes = cards.SelectMany(c => c.Rejections)
            .GroupBy(r => r.Key).Select(g => new CauseCount(g.Key, g.Sum(r => r.Value)))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Cause, StringComparer.Ordinal).Take(5).ToList();

        // Pull requests: only runs with an outcome take part.
        var withPr = cards.Where(c => c.Pr is not null).ToList();
        var completed = withPr.Where(c => c.Pr!.Status == "completed").ToList();
        var abandoned = withPr.Count(c => c.Pr!.Status == "abandoned");
        var prActive = withPr.Count(c => c.Pr!.Status == "active");
        var prDecided = completed.Count + abandoned;
        var prYield = Rate(completed.Count, prDecided, "decided PRs", prDecided, 0);

        var asIsKnown = completed.Where(c => c.MergedAsIs is not null).ToList();
        var asIsRate = Rate(asIsKnown.Count(c => c.MergedAsIs == true), asIsKnown.Count,
            "completed PRs", asIsKnown.Count, completed.Count - asIsKnown.Count);

        var shareKnown = completed.Where(c => c.HumanLinesAdded is not null && c.HumanLinesRemoved is not null
            && c.LinesAdded is not null && c.LinesRemoved is not null).ToList();
        var humanSum = shareKnown.Sum(c => (long)c.HumanLinesAdded!.Value + c.HumanLinesRemoved!.Value);
        var factorySum = shareKnown.Sum(c => (long)c.LinesAdded!.Value + c.LinesRemoved!.Value);
        var humanShare = Rate(humanSum, humanSum + factorySum, "changed lines", shareKnown.Count, completed.Count - shareKnown.Count);

        var merge = completed.Where(c => c.Pr!.ClosedAt is not null)
            .Select(c => c.Pr!.ClosedAt!.Value - c.Pr.CreatedAt).OrderBy(t => t).ToList();
        var mergeLeftOut = completed.Count - merge.Count;
        var mergeMedian = merge.Count == 0 ? Unknown<TimeSpan>(0, mergeLeftOut)
            : new Figure<TimeSpan>(Median(merge), merge.Count, mergeLeftOut);
        var mergeP90 = merge.Count == 0 ? Unknown<TimeSpan>(0, mergeLeftOut)
            : new Figure<TimeSpan>(merge[(int)Math.Ceiling(0.9 * merge.Count) - 1], merge.Count, mergeLeftOut);

        var finalCompleted = completed.Where(c => c.Pr!.Final).ToList();
        var revertRate = Rate(finalCompleted.Count(c => c.Pr!.RevertPrId is not null), finalCompleted.Count,
            "final completed PRs", finalCompleted.Count, completed.Count - finalCompleted.Count);

        var rateRuns = succeeded.Count + failed;
        var successRate = Rate(succeeded.Count, rateRuns, "succeeded or failed runs", rateRuns, 0);

        return new MetricsFigures(cards.Count, succeeded.Count, failed,
            cards.Count(c => c.Outcome == ScorecardOutcome.Stopped),
            cards.Count(c => c.Outcome == ScorecardOutcome.NeedsClarification),
            successRate, firstPass, attempts, interventionsPerRun, withoutIntervention, costPerRun, tokensPerRun,
            costPer100, median, p90, causes,
            completed.Count, abandoned, prActive, prYield, asIsRate, humanShare, mergeMedian, mergeP90, revertRate);
    }

    private static Figure<double> Rate(long numerator, long denominator, string unit, int basedOn, int leftOut) =>
        new(denominator == 0 ? null : (double)numerator / denominator, basedOn, leftOut)
        { Terms = new(numerator, denominator, unit) };

    private static Figure<decimal> CostRate(decimal numerator, long denominator, string unit, int basedOn, int leftOut, int scale = 1) =>
        new(denominator == 0 ? null : numerator / denominator * scale, basedOn, leftOut)
        { Terms = new(numerator, denominator, unit, scale) };

    private static Figure<T> Unknown<T>(int basedOn, int leftOut) where T : struct => new(null, basedOn, leftOut);

    /// <summary>The middle value; the mean of the two middle values for an even count. The list is sorted.</summary>
    private static TimeSpan Median(IReadOnlyList<TimeSpan> sorted) =>
        sorted.Count % 2 == 1
            ? sorted[sorted.Count / 2]
            : TimeSpan.FromTicks((sorted[sorted.Count / 2 - 1].Ticks + sorted[sorted.Count / 2].Ticks) / 2);
}
