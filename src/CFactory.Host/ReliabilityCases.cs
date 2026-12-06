using System.Globalization;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.AspNetCore.SignalR;

namespace CFactory.Host;

internal static class ReliabilityCases
{
    public static string? Validate(ReliabilityCaseQuery query)
    {
        if (query.Filter is null) return "A metrics filter is required.";
        if (query.Filter.Since > query.Filter.Until) return ReliabilityMapper.ReversedDates;
        if (!Enum.IsDefined(query.Figure) || !Enum.IsDefined(query.Basis) || !Enum.IsDefined(query.Sort))
            return "Unknown figure, basis or sort.";
        if (query.Page < 1 || query.PageSize < 1) return "Page and page size must be positive.";
        if (query.IsoYear.HasValue != query.IsoWeek.HasValue || (query.IsoYear is int year && query.IsoWeek is int week &&
            (year is < 1 or > 9999 || week < 1 || week > ISOWeek.GetWeeksInYear(year))))
            return "Supply a valid ISO year and week together.";

        var taskRate = query.Figure is ReliabilityFigure.AttemptsPerStartedTask or ReliabilityFigure.FirstAttemptReviewAcceptance;
        var incident = query.Figure is ReliabilityFigure.ExecutionOnlyIncidents or ReliabilityFigure.AmbiguousFeedbackIncidents;
        if ((query.FinalReviewFixOnly && !taskRate) || (query.State is not null && (!incident ||
            query.State is not (nameof(ExecutionState.Failed) or nameof(ExecutionState.Stopped) or nameof(ExecutionState.Limited)))) ||
            ((query.Source is not null || query.Reason is not null) && query.Figure != ReliabilityFigure.FeedbackEvents) ||
            (query.LegacyCause is not null) != (query.Figure == ReliabilityFigure.LegacyRejectionCause))
            return "Category does not apply to this figure.";

        if (query.Basis == ReliabilityBasis.All || taskRate || query.Figure == ReliabilityFigure.SuccessRate ||
            (IsLegacyCommittedTaskRate(query.Figure) && query.Basis is ReliabilityBasis.Numerator or ReliabilityBasis.Denominator) ||
            (IsLegacyRate(query.Figure) && query.Basis is ReliabilityBasis.Observed or ReliabilityBasis.Unknown)) return null;
        return "Basis does not apply to this figure.";
    }

    public static Task<ReliabilityCasePageDto> GetLinkedAsync(IReliabilityReader? reader, ReliabilityCaseQuery? query)
    {
        if (query is null) throw new HubException("A case query is required.");
        if (Validate(query) is { } error) throw new HubException(error);
        if (reader is null) throw new HubException(ReliabilityMapper.Unavailable);
        return LoadAsync(reader, query);
    }

    public static async Task<ReliabilityCasePageDto> LoadAsync(IReliabilityReader reader, ReliabilityCaseQuery query)
    {
        query = query with { PageSize = Math.Min(100, query.PageSize) };
        var filter = query.Filter;
        var runs = await reader.SelectReliabilityRunsAsync(new(filter.Repo, filter.Model, filter.Since, filter.Until, filter.IncludeBench));
        var rows = new List<ReliabilityCaseDto>();
        foreach (var run in runs)
        {
            if (query.IsoYear is int year && !ReliabilityCaseEvidence.MatchesWeek(run, year, query.IsoWeek!.Value)) continue;
            if (IsRunFigure(query.Figure) && !MatchesRun(run, query)) continue;
            var data = new ReliabilityCaseEvidence(await reader.LoadReliabilityMetricsAsync(run));
            var legacyTaskValues = IsLegacyCommittedTaskRate(query.Figure) &&
                query.Basis is ReliabilityBasis.All or ReliabilityBasis.Numerator or ReliabilityBasis.Denominator;
            var attempts = data.Attempts.StartedTasks.ToDictionary(t => t.Number);
            var tasks = data.Evidence.ExactlyNumberedTasks.ToDictionary(t => t.Number);
            var contributors = legacyTaskValues
                ? data.LegacyCommittedTaskValues()
                    .Where(t => query.Basis != ReliabilityBasis.Numerator ||
                        query.Figure != ReliabilityFigure.LegacyFirstPassYield || t.Attempts == 1)
                    .Select(t => (t.TaskNumber, Evidence: (ReliabilityEvidenceRef?)null, LegacyAttempts: (int?)t.Attempts))
                : Contributors(data, query).Select(t => (TaskNumber: t.Task, t.Evidence, LegacyAttempts: (int?)null));
            foreach (var (number, reference, legacyAttempts) in contributors)
            {
                var task = number.HasValue ? attempts.GetValueOrDefault(number.Value) : null;
                var fixRound = number.HasValue ? tasks[number.Value].FixRound : null;
                var finding = data.LatestBlockingFinding(number);
                int? knownAttempts = task is { IncompleteAttemptIdentity: false } ? task.ObservedAttempts : null;
                rows.Add(new(new(run.Run.Id, number), knownAttempts, task?.ObservedAttempts,
                    fixRound, data.Evidence.Legacy.Replans.Count, run.Run.State.ToString(), run.Reported,
                    finding.Finding is { } f ? new(finding.Task, f.ReviewId, f.FindingIndex, f.Finding.Problem,
                        f.Finding.File, f.Finding.Line, f.Finding.Rule, f.Finding.Criterion) : null,
                    reference, LegacyAttemptContribution: legacyAttempts, LatestBlockingFindingUnavailable: finding.Unavailable));
            }
        }

        var sorted = Sort(rows, query.Sort);
        var offset = ((long)query.Page - 1) * query.PageSize;
        ReliabilityCaseDto[] page = offset >= rows.Count ? [] : sorted.Skip((int)offset).Take(query.PageSize).ToArray();
        var lastPage = Math.Max(1L, (rows.Count + (long)query.PageSize - 1) / query.PageSize);
        return new(query, page, rows.Count, query.Page > 1 ? (int)Math.Min(query.Page - 1L, lastPage) : null,
            offset + page.Length < rows.Count ? query.Page + 1 : null);
    }

    private static IOrderedEnumerable<ReliabilityCaseDto> Sort(IEnumerable<ReliabilityCaseDto> rows, ReliabilityCaseSort sort)
    {
        var ordered = sort switch
        {
            ReliabilityCaseSort.AttemptsAscending => rows.OrderBy(r => r.Attempts is null).ThenBy(r => r.Attempts)
                .ThenByDescending(r => r.ReplanDecisions),
            ReliabilityCaseSort.ReplanDecisionsDescending => rows.OrderByDescending(r => r.ReplanDecisions).ThenByDescending(r => r.Attempts),
            ReliabilityCaseSort.ReplanDecisionsAscending => rows.OrderBy(r => r.ReplanDecisions).ThenByDescending(r => r.Attempts),
            ReliabilityCaseSort.RunTaskAscending => rows.OrderBy(r => r.Target.RunId).ThenBy(r => r.Target.TaskNumber),
            _ => rows.OrderByDescending(r => r.Attempts).ThenByDescending(r => r.ReplanDecisions),
        };
        // Stable evidence keys distinguish multiple persisted events for the same target.
        return ordered.ThenBy(r => r.Target.RunId).ThenBy(r => r.Target.TaskNumber).ThenBy(r => r.Evidence?.Kind)
            .ThenBy(r => r.Evidence?.Id).ThenBy(r => r.Evidence?.FindingIndex);
    }

    private static bool IsRunFigure(ReliabilityFigure figure) => figure is ReliabilityFigure.Runs or ReliabilityFigure.Succeeded
        or ReliabilityFigure.Failed or ReliabilityFigure.Stopped or ReliabilityFigure.NeedsClarification or ReliabilityFigure.Reported
        or ReliabilityFigure.SuccessRate;

    private static bool MatchesRun(ReliabilityRun run, ReliabilityCaseQuery query) => query.Figure switch
    {
        ReliabilityFigure.Succeeded => run.Run.State == RunState.Succeeded,
        ReliabilityFigure.Failed => run.Run.State == RunState.Failed,
        ReliabilityFigure.Stopped => run.Run.State == RunState.Stopped,
        ReliabilityFigure.NeedsClarification => run.Run.State == RunState.NeedsClarification,
        ReliabilityFigure.Reported => run.Reported,
        ReliabilityFigure.SuccessRate when query.Basis == ReliabilityBasis.Unknown => false,
        ReliabilityFigure.SuccessRate when query.Basis == ReliabilityBasis.Numerator => run.Run.State == RunState.Succeeded,
        ReliabilityFigure.SuccessRate => run.Run.State is RunState.Succeeded or RunState.Failed,
        _ => true,
    };

    private static IEnumerable<(int? Task, ReliabilityEvidenceRef? Evidence)> Contributors(ReliabilityCaseEvidence data,
        ReliabilityCaseQuery query)
    {
        if (IsRunFigure(query.Figure)) { yield return (null, null); yield break; }
        switch (query.Figure)
        {
            case ReliabilityFigure.AttemptsPerStartedTask:
            case ReliabilityFigure.FirstAttemptReviewAcceptance:
                foreach (var task in data.Attempts.StartedTasks)
                    if ((!query.FinalReviewFixOnly || task.FixRound is not null) && MatchesTaskRate(task, query))
                        yield return (task.Number, null);
                break;
            case ReliabilityFigure.UnattributableExecutionRows:
                foreach (var row in data.Attempts.UnattributableExecutions)
                    yield return (null, new(ReliabilityEvidenceKind.Execution, row.ExecutionId));
                break;
            case ReliabilityFigure.FeedbackEvents:
            case ReliabilityFigure.LegacyRejectionCause:
                var legacyCauses = query.LegacyCause is null ? null : data.Evidence.FeedbackRows.ToDictionary(e => e.Id,
                    e => RunScorecard.CauseOf(e.Stored.Feedback));
                foreach (var item in data.Rejections.FeedbackEvents)
                    if ((query.Source is null || item.Source == query.Source) && (query.Reason is null || item.Reason == query.Reason) &&
                        (legacyCauses is null || legacyCauses[item.FeedbackId] == query.LegacyCause))
                        yield return (item.TaskNumber, new(ReliabilityEvidenceKind.Feedback, item.FeedbackId));
                break;
            case ReliabilityFigure.ExecutionOnlyIncidents:
            case ReliabilityFigure.AmbiguousFeedbackIncidents:
                var incidents = query.Figure == ReliabilityFigure.ExecutionOnlyIncidents ? data.Rejections.ExecutionOnlyIncidents
                    : data.Rejections.IncidentsWithAmbiguousFeedback;
                foreach (var item in incidents)
                    if (query.State is null || item.State.ToString() == query.State)
                        yield return (item.TaskNumber, new(ReliabilityEvidenceKind.Execution, item.ExecutionId));
                break;
            case ReliabilityFigure.AlreadySatisfied:
            case ReliabilityFigure.NotEstablished:
                var established = query.Figure == ReliabilityFigure.AlreadySatisfied;
                foreach (var task in data.Evidence.ExactlyNumberedTasks)
                    if (data.EstablishedTasks.Contains(task.Number) == established)
                        yield return (task.Number, null);
                // The aggregate includes malformed task rows as not established. There is no
                // legitimate numbered task target for these rows, so link only to their run.
                if (!established)
                    for (int i = data.Evidence.ExactlyNumberedTasks.Count; i < data.Evidence.Legacy.Tasks.Count; i++)
                        yield return (null, null);
                break;
            case ReliabilityFigure.BlockingFindings:
            case ReliabilityFigure.RecordedUnresolvedFindings:
            case ReliabilityFigure.RecordedRegressionFindings:
            case ReliabilityFigure.HistoricalRepeats:
            case ReliabilityFigure.BlockerResolutionUnavailable:
                foreach (var task in data.Repairs.Values)
                    foreach (var finding in task.Reviews.SelectMany(r => r.Findings).Where(f => MatchesFinding(f, query.Figure)))
                        yield return (task.TaskNumber, new(ReliabilityEvidenceKind.ReviewFinding, finding.ReviewId, finding.FindingIndex));
                break;
            case ReliabilityFigure.TaskReviewClearances:
            case ReliabilityFigure.ClearancesWithUncertainAttribution:
            case ReliabilityFigure.UnreadableFindingReviews:
                foreach (var task in data.Repairs.Values)
                    foreach (var review in task.Reviews.Where(r => query.Figure switch
                    {
                        ReliabilityFigure.TaskReviewClearances => r.ClearsTaskReview,
                        ReliabilityFigure.ClearancesWithUncertainAttribution => r.ClearsTaskReview && r.ClearanceAttributionUncertain,
                        _ => !r.FindingsAvailable,
                    }))
                        yield return (task.TaskNumber, new(ReliabilityEvidenceKind.Review, review.ReviewId));
                break;
            default:
                if (MatchesLegacy(data.LegacyMembership, query)) yield return (null, null);
                break;
        }
    }

    private static bool MatchesTaskRate(ReliabilityStartedTask task, ReliabilityCaseQuery query) => query.Basis switch
    {
        ReliabilityBasis.All => true,
        _ when query.Figure == ReliabilityFigure.AttemptsPerStartedTask => query.Basis switch
        {
            ReliabilityBasis.Numerator => task.ObservedAttempts > 0,
            ReliabilityBasis.Unknown => task.IncompleteAttemptIdentity,
            _ => true, // Incomplete starts still contribute to the observed denominator.
        },
        ReliabilityBasis.Numerator => task.FirstAttemptApproved == true,
        ReliabilityBasis.Unknown => task.FirstAttemptApproved is null,
        _ => task.FirstAttemptApproved.HasValue,
    };

    private static bool MatchesFinding(ReliabilityRepairFinding finding, ReliabilityFigure figure) => figure switch
    {
        ReliabilityFigure.BlockingFindings => finding.IsBlocking,
        ReliabilityFigure.RecordedUnresolvedFindings => finding.RecordedUnresolved,
        ReliabilityFigure.RecordedRegressionFindings => finding.RecordedRegression,
        ReliabilityFigure.HistoricalRepeats => finding.HistoricalRepeat == true,
        _ => finding.Resolution == ReliabilityBlockerResolution.Unavailable,
    };

    private static bool IsLegacyCommittedTaskRate(ReliabilityFigure figure) => figure is ReliabilityFigure.LegacyFirstPassYield
        or ReliabilityFigure.LegacyAttemptsPerCommittedTask;

    private static bool IsLegacyRate(ReliabilityFigure figure) => IsLegacyCommittedTaskRate(figure) || figure is
        ReliabilityFigure.LegacyInterventionsPerRun
        or ReliabilityFigure.LegacyRunsWithoutIntervention or ReliabilityFigure.LegacyCostPerSucceededRun
        or ReliabilityFigure.LegacyTokensPerSucceededRun or ReliabilityFigure.LegacyCostPer100ChangedLines
        or ReliabilityFigure.LegacyActiveTime or ReliabilityFigure.LegacyPrYield or ReliabilityFigure.LegacyMergedAsIs
        or ReliabilityFigure.LegacyHumanLinesShare or ReliabilityFigure.LegacyTimeToMerge or ReliabilityFigure.LegacyPossibleRevert;

    private static bool MatchesLegacy(MetricsFigures f, ReliabilityCaseQuery query)
    {
        var (observed, unknown) = query.Figure switch
        {
            ReliabilityFigure.LegacyFirstPassYield => Basis(f.FirstPassYield),
            ReliabilityFigure.LegacyAttemptsPerCommittedTask => Basis(f.AttemptsPerCommittedTask),
            ReliabilityFigure.LegacyInterventionsPerRun => Basis(f.InterventionsPerRun),
            ReliabilityFigure.LegacyRunsWithoutIntervention => Basis(f.RunsWithoutIntervention),
            ReliabilityFigure.LegacyCostPerSucceededRun => Basis(f.CostPerSucceededRun),
            ReliabilityFigure.LegacyTokensPerSucceededRun => Basis(f.TokensPerSucceededRun),
            ReliabilityFigure.LegacyCostPer100ChangedLines => Basis(f.CostPer100ChangedLines),
            ReliabilityFigure.LegacyActiveTime => Basis(f.ActiveTimeMedian),
            ReliabilityFigure.LegacyPrYield => Basis(f.PrYield),
            ReliabilityFigure.LegacyPrCompleted => (f.PrCompleted, 0),
            ReliabilityFigure.LegacyPrAbandoned => (f.PrAbandoned, 0),
            ReliabilityFigure.LegacyPrActive => (f.PrActive, 0),
            ReliabilityFigure.LegacyMergedAsIs => Basis(f.MergedAsIsRate),
            ReliabilityFigure.LegacyHumanLinesShare => Basis(f.HumanLinesShare),
            ReliabilityFigure.LegacyTimeToMerge => Basis(f.TimeToMergeMedian),
            ReliabilityFigure.LegacyPossibleRevert => Basis(f.PossibleRevertRate),
            _ => (0, 0),
        };
        return query.Basis switch
        {
            ReliabilityBasis.Observed => observed > 0,
            ReliabilityBasis.Unknown => unknown > 0,
            _ => observed > 0 || unknown > 0,
        };
    }

    private static (int Observed, int Unknown) Basis<T>(Figure<T>? f) where T : struct => (f?.BasedOn ?? 0, f?.LeftOut ?? 0);
}
