using CFactory.Contracts;
using CFactory.Core.Metrics;
using Microsoft.AspNetCore.SignalR;

namespace CFactory.Host;

internal static class ReliabilityMapper
{
    public const string ReversedDates = "since must not be after until.";
    public const string Unavailable = "This store does not support reliability reporting.";

    public static async Task<ReliabilityReportDto> GetReportAsync(IReliabilityReader reader, MetricsQuery query)
    {
        var report = await LoadAsync(reader, query);
        return new(query, report.Total, report.EnumerateWeeks().ToList(), report.Legacy, report.TaskMetrics, report.Rejections,
            report.AlreadySatisfied, report.RepairProgress);
    }

    public static Task<ReliabilityLinkReportDto> GetLinkedReportAsync(IReliabilityReader? reader, MetricsQuery query)
    {
        if (query.Since > query.Until) throw new HubException(ReversedDates);
        if (reader is null) throw new HubException(Unavailable);
        return LoadAsync(reader, query);
    }

    private static async Task<ReliabilityLinkReportDto> LoadAsync(IReliabilityReader reader, MetricsQuery query)
    {
        var report = await ReliabilityReport.LoadAsync(reader,
            new MetricsFilter(query.Repo, query.Model, query.Since, query.Until, query.IncludeBench));
        var weeks = report.WeekSeries;
        return new(query, ToDto(report.Total), weeks.FirstMonday, weeks.LastMonday,
            weeks.Populated.Select(w => new ReliabilityWeekDto(w.IsoYear, w.IsoWeek, ToDto(w.Outcomes), ToDto(w.TaskMetrics))).ToList(),
            MetricsMapper.ToDto(query, report.Legacy), ToDto(report.TaskMetrics), ToDto(report.Rejections),
            new(report.AlreadySatisfied.Established, report.AlreadySatisfied.NotEstablished), ToDto(report.RepairProgress));
    }

    private static ReliabilityRepairMetricsDto ToDto(ReliabilityRepairMetrics metrics) =>
        new(metrics.BlockingFindings, metrics.RecordedUnresolvedFindings, metrics.RecordedRegressionFindings,
            metrics.HistoricalRepeats, metrics.TaskReviewClearances, metrics.BlockerResolutionUnavailable, metrics.UnreadableFindingReviews,
            metrics.ClearancesWithUncertainAttribution);

    private static ReliabilityRejectionMetricsDto ToDto(ReliabilityRejectionMetrics metrics) =>
        new(metrics.BySourceAndReason.Select(c => new ReliabilityRejectionCauseDto(c.Source, c.Reason, c.Events)).ToList(),
            ToDto(metrics.ExecutionOnlyByState), ToDto(metrics.AmbiguousFeedbackByState));

    private static IReadOnlyList<ReliabilityIncidentCountDto> ToDto(IReadOnlyList<ReliabilityIncidentCount> counts) =>
        counts.Select(c => new ReliabilityIncidentCountDto(c.State.ToString(), c.ExecutionRows)).ToList();

    private static ReliabilityOutcomesDto ToDto(ReliabilityOutcomes o) =>
        new(o.Runs, o.Succeeded, o.Failed, o.Stopped, o.NeedsClarification, o.Reported,
            new(o.SuccessRate, o.Succeeded, o.SuccessDenominator, "runs", 0));

    private static ReliabilityTaskMetricsDto ToDto(ReliabilityTaskMetrics m) =>
        new(ToDto(m.AllStartedTasks), ToDto(m.FinalReviewFixTasks), m.UnattributableExecutionRows);

    private static ReliabilityTaskRatesDto ToDto(ReliabilityTaskRates r) =>
        new(new(r.AttemptsPerStartedTask, r.ObservedAttempts, r.Started, "started tasks", r.IncompleteAttempts),
            new(r.FirstAttemptReviewAcceptance, r.Approved, r.KnownVerdicts, "started tasks", r.UnknownVerdicts));
}
