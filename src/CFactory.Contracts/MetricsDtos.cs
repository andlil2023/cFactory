namespace CFactory.Contracts;

/// <summary>Filter of the factory metrics. Since and Until are inclusive UTC dates of finished_at.</summary>
public sealed record MetricsQuery(string? Repo = null, string? Model = null, DateOnly? Since = null, DateOnly? Until = null,
    bool IncludeBench = false);

/// <summary>A figure. Value is null when unknown (shown as "-"). Time figures are in seconds, cost in notional USD.</summary>
public sealed record FigureDto(double? Value, int BasedOn, int LeftOut);

public sealed record CauseCountDto(string Cause, int Count);

/// <summary>Observed terms before rounding. Scale is 100 for a per-100 rate.</summary>
public sealed record LegacyRateTermsDto(decimal Numerator, long Denominator, string Unit, int Scale = 1);

public sealed record MetricsFiguresDto(
    int Runs, int Succeeded, int Failed, int Stopped, int NeedsClarification,
    FigureDto SuccessRate, FigureDto FirstPassYield, FigureDto AttemptsPerCommittedTask,
    FigureDto InterventionsPerRun, FigureDto RunsWithoutIntervention,
    FigureDto CostPerSucceededRun, FigureDto TokensPerSucceededRun, FigureDto CostPer100ChangedLines,
    FigureDto ActiveTimeMedianSeconds, FigureDto ActiveTimeP90Seconds,
    IReadOnlyList<CauseCountDto> TopRejectionCauses,
    int PrCompleted = 0, int PrAbandoned = 0, int PrActive = 0,
    FigureDto? PrYield = null, FigureDto? MergedAsIsRate = null, FigureDto? HumanLinesShare = null,
    FigureDto? TimeToMergeMedianSeconds = null, FigureDto? TimeToMergeP90Seconds = null,
    FigureDto? PossibleRevertRate = null)
{
    public IReadOnlyDictionary<ReliabilityFigure, LegacyRateTermsDto>? RateTerms { get; init; }
}

public sealed record WeekMetricsDto(int IsoYear, int IsoWeek, string Label, MetricsFiguresDto Figures);

public sealed record MetricsDto(MetricsQuery Query, MetricsFiguresDto Total, IReadOnlyList<WeekMetricsDto> Weeks);

/// <summary>Tokens and notional cost of one role; null is unknown.</summary>
public sealed record RoleUsageDto(string Role, int? Input, int? CacheRead, int? CacheCreation, int? Output, decimal? Cost);

public sealed record ReviewerFinalDto(string Reviewer, string? Status);

public sealed record SpecificationFiguresDto(int Criteria, int BlockingGaps, int AssumptionNotes);

/// <summary>Outcome is "open", "succeeded", "failed", "stopped" or "needs-clarification". Null numbers are unknown.</summary>
public sealed record ScorecardDto(
    long RunId, string Outcome, int CommittedTasks, int PlannedTasks, int Replans,
    double? FirstPassYield, double? AttemptsPerCommittedTask,
    IReadOnlyDictionary<string, int> Rejections,
    int ReviewRounds, IReadOnlyList<ReviewerFinalDto> Reviewers,
    IReadOnlyDictionary<string, int> Interventions, bool InterventionsPartial,
    SpecificationFiguresDto? Specification,
    int ChangedFiles, int? LinesAdded, int? LinesRemoved,
    IReadOnlyList<RoleUsageDto> UsageByRole, RoleUsageDto TotalUsage,
    double? WallClockSeconds, double? PausedSeconds, double? ActiveSeconds, double VerifySeconds,
    string? PrStatus = null, double? TimeToMergeSeconds = null, bool? MergedAsIs = null,
    int? HumanCommits = null, int? HumanLinesAdded = null, int? HumanLinesRemoved = null,
    long? RevertPrId = null);
