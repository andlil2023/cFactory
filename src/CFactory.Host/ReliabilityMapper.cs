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
        var report = await LoadAsync(reader, query, includeCaseSample: true);
        return new(query, report.Total, report.EnumerateWeeks().ToList(), report.Legacy, report.TaskMetrics, report.Rejections,
            report.AlreadySatisfied, report.RepairProgress)
        {
            FirstRepairCoverage = report.FirstRepairCoverage,
            Convergence = report.Convergence,
            PanelConsolidation = report.PanelConsolidation,
        };
    }

    public static Task<ReliabilityLinkReportDto> GetLinkedReportAsync(IReliabilityReader? reader, MetricsQuery query)
    {
        if (query.Since > query.Until) throw new HubException(ReversedDates);
        if (reader is null) throw new HubException(Unavailable);
        return LoadAsync(reader, query);
    }

    private static async Task<ReliabilityLinkReportDto> LoadAsync(IReliabilityReader reader, MetricsQuery query,
        bool includeCaseSample = false)
    {
        var report = await ReliabilityReport.LoadAsync(reader,
            new MetricsFilter(query.Repo, query.Model, query.Since, query.Until, query.IncludeBench));
        var weeks = report.WeekSeries;
        return new(query, ToDto(report.Total), weeks.FirstMonday, weeks.LastMonday,
            weeks.Populated.Select(w => new ReliabilityWeekDto(w.IsoYear, w.IsoWeek, ToDto(w.Outcomes), ToDto(w.TaskMetrics))).ToList(),
            MetricsMapper.ToDto(query, report.Legacy), ToDto(report.TaskMetrics), ToDto(report.Rejections),
            new(report.AlreadySatisfied.Established, report.AlreadySatisfied.NotEstablished), ToDto(report.RepairProgress))
        {
            FirstRepairCoverage = ToCoverage(report.FirstRepairCases, includeCaseSample ? 100 : 0),
            Convergence = ToConvergence(report, includeCaseSample ? 100 : 0),
            PanelConsolidation = ToPanelConsolidation(report, includeCaseSample ? 100 : 0),
        };
    }

    internal static ReliabilityFirstRepairCoverageDto ToCoverage(IReadOnlyList<ReliabilityFirstRepairCase> cases, int sampleLimit) =>
        new(cases.Take(sampleLimit).Select(c => new ReliabilityFirstRepairCaseDto(c.RunId,
            c.TaskNumber, c.ReviewId, c.ReviewExecutionId, c.FindingIndex, c.Disposition, c.RepairExecutionId,
            c.NextReviewId, c.NextReviewExecutionId, c.NextFindingIndex)).ToArray())
        {
            TotalCases = cases.Count,
            ExcludedHistoriesByReason = cases.Where(c => c.FindingIndex is null).GroupBy(c => c.Disposition)
                .ToDictionary(g => g.Key, g => g.Count()),
            UnknownFindingsByReason = cases.Where(c => c.FindingIndex.HasValue && c.Disposition != "unresolved")
                .GroupBy(c => c.Disposition).ToDictionary(g => g.Key, g => g.Count()),
        };

    private static ReliabilityConvergenceDto ToConvergence(ReliabilityReport report, int sampleLimit)
    {
        var c = report.Convergence;
        return new(c.LinkedRecurringFindings, c.UnknownRecurrenceFindings, c.ExcludedRecurrenceReviews,
            c.RepairAttempts, c.UnchangedCandidateAttempts, c.ChangedCandidateAttempts, c.UnknownRepairAttempts,
            c.UnknownRecurrenceByReason, c.ExcludedReviewsByReason, c.UnknownRepairsByReason)
        {
            RecurrenceCases = report.RecurrenceCases.Take(sampleLimit).Select(row => new ReliabilityRecurrenceCaseDto(
                row.RunId, row.TaskNumber, row.ReviewId, row.ReviewExecutionId, row.FindingIndex, row.PriorReviewId,
                row.PriorReviewExecutionId, row.PriorFindingIndex, row.Disposition)).ToArray(),
            RepairCases = report.RepairComparisonCases.Take(sampleLimit).Select(row => new ReliabilityRepairComparisonCaseDto(
                row.RunId, row.TaskNumber, row.ExecutionId, row.PriorExecutionId, row.SourceReviewExecutionId,
                row.FeedbackId, row.PriorFeedbackId, row.Disposition)).ToArray(),
        };
    }

    private static ReliabilityPanelConsolidationDto ToPanelConsolidation(ReliabilityReport report, int sampleLimit)
    {
        var p = report.PanelConsolidation;
        return new(p.SourceFindings, p.MappedSourceFindings, p.SupportedSourceFindings, p.SupportedGroups,
            p.ConsolidatedGroups, p.ConsolidatedSourceFindings, p.UnknownMappingFindings, p.ExcludedPanelReviews,
            p.AssignmentRows, p.DistinctAssignedGroups, p.RepeatedAssignmentRows, p.ContextOnlyAssignments,
            p.InvalidAssignments, p.UnavailablePanelRuns, p.UnavailableAssignmentRuns,
            p.UnknownMappingByReason, p.UnknownGroupingByReason, p.ExcludedReviewsByReason)
        {
            Cases = report.PanelFindingCases.Take(sampleLimit).Select(c => new ReliabilityPanelFindingCaseDto(c.RunId,
                c.Round, c.ReviewId, c.FindingIndex, c.TaskNumber, c.GroupReviewId, c.GroupFindingIndex, c.Disposition)).ToArray(),
            AssignmentIssues = report.PanelAssignmentIssues.Take(sampleLimit).Select(c => new ReliabilityPanelAssignmentIssueDto(
                c.RunId, c.RowIndex, c.TaskNumber, c.ReferenceIndex, c.Reason)).ToArray(),
            TotalAssignmentIssues = report.PanelAssignmentIssues.Count,
        };
    }

    private static ReliabilityRepairMetricsDto ToDto(ReliabilityRepairMetrics metrics) =>
        new(metrics.BlockingFindings, metrics.RecordedUnresolvedFindings, metrics.RecordedRegressionFindings,
            metrics.HistoricalRepeats, metrics.TaskReviewClearances, metrics.BlockerResolutionUnavailable, metrics.UnreadableFindingReviews,
            metrics.ClearancesWithUncertainAttribution, metrics.FirstRepairEvaluableFindings,
            metrics.FirstRepairUnresolvedFindings, metrics.FirstRepairUnknownFindings);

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
