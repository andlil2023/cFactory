namespace CFactory.Contracts;

// A missing state is not a withdrawal. The host requires an explicit true or false.
public sealed record ExternalCompletionRequest(bool? Reported, string? Note = null);

public sealed record ExternalCompletionRevisionDto(long Id, bool Reported, string? Note, DateTimeOffset CreatedAt);

/// <summary>Oldest revision first. An empty history means Not reported; a missing response does not.</summary>
public sealed record ExternalCompletionHistoryDto(long RunId, IReadOnlyList<ExternalCompletionRevisionDto> Revisions)
{
    public bool Reported => Revisions.Count > 0 && Revisions[^1].Reported;
}

/// <summary>Current marker without note text. A null response is not a negative report.</summary>
public sealed record ExternalCompletionMarkerDto(long RunId, long? LatestRevisionId, bool Reported);

/// <summary>Start after ID 0, with ThroughRevisionId from the marker; keep that upper bound for every page.</summary>
public sealed record ExternalCompletionPageQuery(long RunId, long AfterRevisionId, long ThroughRevisionId);

public sealed record ExternalCompletionRevisionHeaderDto(long Id, bool Reported, DateTimeOffset CreatedAt, int? NoteUtf8Length);

/// <summary>Oldest first; pass NextAfterRevisionId to get the next page, or stop when it is null.</summary>
public sealed record ExternalCompletionPageDto(IReadOnlyList<ExternalCompletionRevisionHeaderDto> Revisions, long? NextAfterRevisionId);

/// <summary>
/// Requests a bounded byte array (null for a missing note, wrong run/revision or out-of-range offset).
/// Start at zero and advance by bytes returned, up to NoteUtf8Length. Decode the joined bytes as UTF-8,
/// not individual chunks: a multibyte character can straddle the boundary.
/// </summary>
public sealed record ExternalCompletionNoteQuery(long RunId, long RevisionId, int Offset);

public sealed record ReliabilityRateDto(double? Value, int Numerator, int Denominator, string Unit, int Unknown);

public sealed record ReliabilityOutcomesDto(int Runs, int Succeeded, int Failed, int Stopped, int NeedsClarification,
    int Reported, ReliabilityRateDto SuccessRate);

/// <summary>Acceptance unknowns are excluded from its denominator; attempt unknowns are included in its denominator.</summary>
public sealed record ReliabilityTaskRatesDto(ReliabilityRateDto AttemptsPerStartedTask, ReliabilityRateDto FirstAttemptReviewAcceptance);

/// <summary>Final review fix tasks are a subset of all started tasks. Unattributable executions are rows, not tasks.</summary>
public sealed record ReliabilityTaskMetricsDto(ReliabilityTaskRatesDto AllStartedTasks, ReliabilityTaskRatesDto FinalReviewFixTasks,
    int UnattributableExecutionRows)
{
    internal static ReliabilityTaskMetricsDto Empty { get; } = new(EmptyRates, EmptyRates, 0);

    private static ReliabilityTaskRatesDto EmptyRates => new(new(null, 0, 0, "started tasks", 0), new(null, 0, 0, "started tasks", 0));
}

public sealed record ReliabilityWeekDto(int IsoYear, int IsoWeek, ReliabilityOutcomesDto Outcomes, ReliabilityTaskMetricsDto TaskMetrics);

public sealed record ReliabilityRejectionCauseDto(string Source, string Reason, int Events);

public sealed record ReliabilityIncidentCountDto(string State, int ExecutionRows);

/// <summary>
/// Separate evidence populations, not additive as failures. Ambiguous rows share an attempt scope
/// with feedback but are not linked to it. None of these counts describes a run's terminal cause.
/// </summary>
public sealed record ReliabilityRejectionMetricsDto(IReadOnlyList<ReliabilityRejectionCauseDto> BySourceAndReason,
    IReadOnlyList<ReliabilityIncidentCountDto> ExecutionOnlyByState,
    IReadOnlyList<ReliabilityIncidentCountDto> AmbiguousFeedbackByState)
{
    public int FeedbackEvents => BySourceAndReason.Sum(c => c.Events);
    public int ExecutionOnlyRows => ExecutionOnlyByState.Sum(c => c.ExecutionRows);
}

/// <summary>Counts persisted tasks in the cohort. Not established means no qualifying evidence, not a rejection.</summary>
public sealed record ReliabilitySatisfactionMetricsDto(int Established, int NotEstablished);

/// <summary>
/// Independent counts of recorded must findings and task-review clearance events, not a stacked total.
/// A repeat can also have a recorded origin. Clearance does not resolve any individual blocker.
/// ClearancesWithUncertainAttribution is a subset of TaskReviewClearances: the known review order
/// establishes those events, but an undated approval makes it unclear which review first cleared the task.
/// </summary>
public sealed record ReliabilityRepairMetricsDto(int BlockingFindings, int RecordedUnresolvedFindings, int RecordedRegressionFindings,
    int HistoricalRepeats, int TaskReviewClearances, int BlockerResolutionUnavailable, int UnreadableFindingReviews,
    int ClearancesWithUncertainAttribution, int FirstRepairEvaluableFindings = 0,
    int FirstRepairUnresolvedFindings = 0, int FirstRepairUnknownFindings = 0)
{
    public int FirstRepairTraceableFindings => FirstRepairEvaluableFindings + FirstRepairUnknownFindings;
    public int FirstRepairResolvedFindings => FirstRepairEvaluableFindings - FirstRepairUnresolvedFindings;
    public double? FirstRepairResolutionRate => FirstRepairEvaluableFindings == 0 ? null :
        (double)FirstRepairResolvedFindings / FirstRepairEvaluableFindings;
}

/// <summary>Safe references only. Null FindingIndex means an excluded history, not an unknown finding.
/// Finding indices are zero-based in the stored review row.</summary>
public sealed record ReliabilityFirstRepairCaseDto(long RunId, int? TaskNumber, long? ReviewId,
    long? ReviewExecutionId, int? FindingIndex, string Disposition, long? RepairExecutionId,
    long? NextReviewId, long? NextReviewExecutionId, int? NextFindingIndex);

/// <summary>Reason counts cover the full selection. Cases is a bounded sample (empty on the compact link),
/// not the population used to calculate counts. Full contributor identities remain in the core projection.</summary>
public sealed record ReliabilityFirstRepairCoverageDto(IReadOnlyList<ReliabilityFirstRepairCaseDto> Cases)
{
    public int TotalCases { get; init; } = Cases.Count;
    public bool CasesTruncated => Cases.Count < TotalCases;
    public IReadOnlyDictionary<string, int> ExcludedHistoriesByReason { get; init; } = ByReason(Cases.Where(c => c.FindingIndex is null));
    public IReadOnlyDictionary<string, int> UnknownFindingsByReason { get; init; } =
        ByReason(Cases.Where(c => c.FindingIndex.HasValue && c.Disposition != "unresolved"));

    private static IReadOnlyDictionary<string, int> ByReason(IEnumerable<ReliabilityFirstRepairCaseDto> cases) =>
        cases.GroupBy(c => c.Disposition).ToDictionary(g => g.Key, g => g.Count());
}

/// <summary>Weeks use UTC factory finish, including empty weeks between the effective bounds.</summary>
public sealed record ReliabilityReportDto(MetricsQuery Query, ReliabilityOutcomesDto Total,
    IReadOnlyList<ReliabilityWeekDto> Weeks, MetricsDto Legacy, ReliabilityTaskMetricsDto TaskMetrics,
    ReliabilityRejectionMetricsDto Rejections, ReliabilitySatisfactionMetricsDto AlreadySatisfied, ReliabilityRepairMetricsDto RepairProgress)
{
    public ReliabilityFirstRepairCoverageDto FirstRepairCoverage { get; init; } = new([]);
    public ReliabilityConvergenceDto Convergence { get; init; } = ReliabilityConvergenceDto.Empty;
    public ReliabilityPanelConsolidationDto PanelConsolidation { get; init; } = ReliabilityPanelConsolidationDto.Empty;
}

/// <summary>
/// Compact link response: the inclusive Monday bounds and populated bins describe the entire series
/// without sending a SignalR completion entry for every empty week. Null bounds mean no series.
/// </summary>
public sealed record ReliabilityLinkReportDto(MetricsQuery Query, ReliabilityOutcomesDto Total, DateOnly? FirstMonday,
    DateOnly? LastMonday, IReadOnlyList<ReliabilityWeekDto> PopulatedWeeks, MetricsDto Legacy, ReliabilityTaskMetricsDto TaskMetrics,
    ReliabilityRejectionMetricsDto Rejections, ReliabilitySatisfactionMetricsDto AlreadySatisfied, ReliabilityRepairMetricsDto RepairProgress)
{
    public ReliabilityFirstRepairCoverageDto FirstRepairCoverage { get; init; } = new([]);
    public ReliabilityConvergenceDto Convergence { get; init; } = ReliabilityConvergenceDto.Empty;
    public ReliabilityPanelConsolidationDto PanelConsolidation { get; init; } = ReliabilityPanelConsolidationDto.Empty;

    public IEnumerable<ReliabilityWeekDto> EnumerateWeeks()
    {
        if (FirstMonday is not { } first || LastMonday is not { } last) yield break;
        var populated = PopulatedWeeks.ToDictionary(w => (w.IsoYear, w.IsoWeek));
        var empty = new ReliabilityOutcomesDto(0, 0, 0, 0, 0, 0, new(null, 0, 0, "runs", 0));
        // Step by day number so even a range ending in DateOnly.MaxValue cannot overflow DateOnly.
        for (var day = first.DayNumber; day <= last.DayNumber; day += 7)
        {
            var monday = DateOnly.FromDayNumber(day).ToDateTime(TimeOnly.MinValue);
            var key = (System.Globalization.ISOWeek.GetYear(monday), System.Globalization.ISOWeek.GetWeekOfYear(monday));
            yield return populated.TryGetValue(key, out var week) ? week : new(key.Item1, key.Item2, empty, ReliabilityTaskMetricsDto.Empty);
        }
    }
}
