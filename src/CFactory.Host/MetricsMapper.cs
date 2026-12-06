using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;

namespace CFactory.Host;

/// <summary>Loads the stored data, runs the Core computation and maps the result to DTOs. Used by the API and the dashboard link.</summary>
public static class MetricsMapper
{
    /// <summary>The scorecard of a run; null when the run does not exist.</summary>
    public static async Task<ScorecardDto?> GetScorecardAsync(IRunStore store, long runId)
    {
        var data = await RunMetricsData.LoadAsync(store, runId);
        return data is null ? null : ToDto(RunScorecard.Compute(data));
    }

    public static async Task<MetricsDto> GetMetricsAsync(IRunStore store, MetricsQuery query)
    {
        var runs = await RunMetricsData.LoadFinishedRepositoryRunsAsync(store);
        var report = FactoryMetrics.Compute(runs, new MetricsFilter(query.Repo, query.Model, query.Since, query.Until, query.IncludeBench));
        return ToDto(query, report);
    }

    public static MetricsDto ToDto(MetricsQuery query, MetricsReport report) =>
        new(query, ToDto(report.Total),
            report.Weeks.Select(w => new WeekMetricsDto(w.IsoYear, w.IsoWeek, w.Label, ToDto(w.Figures))).ToList());

    public static MetricsFiguresDto ToDto(MetricsFigures f) => new(
        f.Runs, f.Succeeded, f.Failed, f.Stopped, f.NeedsClarification,
        Fig(f.SuccessRate), Fig(f.FirstPassYield), Fig(f.AttemptsPerCommittedTask),
        Fig(f.InterventionsPerRun), Fig(f.RunsWithoutIntervention),
        Fig(f.CostPerSucceededRun), Fig(f.TokensPerSucceededRun), Fig(f.CostPer100ChangedLines),
        Fig(f.ActiveTimeMedian), Fig(f.ActiveTimeP90),
        f.TopRejectionCauses.Select(c => new CauseCountDto(c.Cause, c.Count)).ToList(),
        f.PrCompleted, f.PrAbandoned, f.PrActive,
        Fig(f.PrYield), Fig(f.MergedAsIsRate), Fig(f.HumanLinesShare),
        Fig(f.TimeToMergeMedian), Fig(f.TimeToMergeP90), Fig(f.PossibleRevertRate))
    {
        RateTerms = RateTermsFor(f),
    };

    private static IReadOnlyDictionary<ReliabilityFigure, LegacyRateTermsDto> RateTermsFor(MetricsFigures f)
    {
        var terms = new Dictionary<ReliabilityFigure, LegacyRateTermsDto>();
        Add(ReliabilityFigure.SuccessRate, f.SuccessRate.Terms);
        Add(ReliabilityFigure.LegacyFirstPassYield, f.FirstPassYield.Terms);
        Add(ReliabilityFigure.LegacyAttemptsPerCommittedTask, f.AttemptsPerCommittedTask.Terms);
        Add(ReliabilityFigure.LegacyInterventionsPerRun, f.InterventionsPerRun.Terms);
        Add(ReliabilityFigure.LegacyRunsWithoutIntervention, f.RunsWithoutIntervention.Terms);
        Add(ReliabilityFigure.LegacyCostPerSucceededRun, f.CostPerSucceededRun.Terms);
        Add(ReliabilityFigure.LegacyTokensPerSucceededRun, f.TokensPerSucceededRun.Terms);
        Add(ReliabilityFigure.LegacyCostPer100ChangedLines, f.CostPer100ChangedLines.Terms);
        Add(ReliabilityFigure.LegacyPrYield, f.PrYield?.Terms);
        Add(ReliabilityFigure.LegacyMergedAsIs, f.MergedAsIsRate?.Terms);
        Add(ReliabilityFigure.LegacyHumanLinesShare, f.HumanLinesShare?.Terms);
        Add(ReliabilityFigure.LegacyPossibleRevert, f.PossibleRevertRate?.Terms);
        return terms;

        void Add(ReliabilityFigure figure, RateTerms? rate)
        {
            if (rate is not null) terms.Add(figure, new(rate.Numerator, rate.Denominator, rate.Unit, rate.Scale));
        }
    }

    public static ScorecardDto ToDto(RunScorecard c) => new(
        c.RunId, OutcomeName(c.Outcome), c.CommittedTasks, c.PlannedTasks, c.Replans,
        c.FirstPassYield, c.AttemptsPerCommittedTask,
        new Dictionary<string, int>(c.Rejections),
        c.ReviewRounds, c.Reviewers.Select(r => new ReviewerFinalDto(r.Reviewer, r.Status?.ToString())).ToList(),
        new Dictionary<string, int>(c.Interventions), c.InterventionsPartial,
        c.Specification is { } s ? new SpecificationFiguresDto(s.Criteria, s.BlockingGaps, s.AssumptionNotes) : null,
        c.ChangedFiles, c.LinesAdded, c.LinesRemoved,
        c.UsageByRole.Select(Usage).ToList(), Usage(c.TotalUsage),
        c.WallClock?.TotalSeconds, c.Paused?.TotalSeconds, c.Active?.TotalSeconds, c.VerifyTime.TotalSeconds,
        c.PrStatus, c.TimeToMerge?.TotalSeconds, c.MergedAsIs, c.HumanCommits, c.HumanLinesAdded, c.HumanLinesRemoved,
        c.RevertPrId);

    private static RoleUsageDto Usage(RoleUsage u) => new(u.Role, u.Input, u.CacheRead, u.CacheCreation, u.Output, u.Cost);

    private static string OutcomeName(ScorecardOutcome outcome) => outcome switch
    {
        ScorecardOutcome.NeedsClarification => "needs-clarification",
        _ => outcome.ToString().ToLowerInvariant(),
    };

    private static FigureDto Fig(Figure<double>? f) => f is null ? new FigureDto(null, 0, 0) : new(f.Value, f.BasedOn, f.LeftOut);
    private static FigureDto Fig(Figure<TimeSpan>? f) => f is null ? new FigureDto(null, 0, 0) : new(f.Value?.TotalSeconds, f.BasedOn, f.LeftOut);
    private static FigureDto Fig(Figure<decimal> f) => new(f.Value is { } v ? (double)v : null, f.BasedOn, f.LeftOut);
}
