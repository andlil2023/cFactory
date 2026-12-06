namespace CFactory.Contracts;

public enum ReliabilityFigure
{
    Runs, Succeeded, Failed, Stopped, NeedsClarification, Reported, SuccessRate,
    AttemptsPerStartedTask, FirstAttemptReviewAcceptance, UnattributableExecutionRows,
    FeedbackEvents, ExecutionOnlyIncidents, AmbiguousFeedbackIncidents,
    AlreadySatisfied, NotEstablished,
    BlockingFindings, RecordedUnresolvedFindings, RecordedRegressionFindings, HistoricalRepeats,
    TaskReviewClearances, BlockerResolutionUnavailable, UnreadableFindingReviews, ClearancesWithUncertainAttribution,
    LegacyFirstPassYield, LegacyAttemptsPerCommittedTask, LegacyInterventionsPerRun, LegacyRunsWithoutIntervention,
    LegacyCostPerSucceededRun, LegacyTokensPerSucceededRun, LegacyCostPer100ChangedLines,
    LegacyActiveTime, LegacyRejectionCause, LegacyPrYield, LegacyPrCompleted, LegacyPrAbandoned, LegacyPrActive,
    LegacyMergedAsIs, LegacyHumanLinesShare, LegacyTimeToMerge, LegacyPossibleRevert,
}

/// <summary>Observed selects the displayed basis, Unknown its coverage gap. Numerator and Denominator select rate terms.
/// All includes both observed and unknown records; for counts it selects the counted population.
/// For the legacy committed-task rates, All and Denominator select the numbered tasks behind the value,
/// Numerator selects the first-pass tasks or the tasks whose attempts are summed, and Observed and Unknown
/// select the included and excluded runs respectively, matching the legacy run-level coverage figures.</summary>
public enum ReliabilityBasis { All, Observed, Unknown, Numerator, Denominator }

public enum ReliabilityCaseSort { Default, AttemptsAscending, ReplanDecisionsDescending, ReplanDecisionsAscending, RunTaskAscending }

/// <summary>Week refers to UTC factory finish. Source/reason filter feedback; State filters incidents;
/// LegacyRejectionCause requires a LegacyCause from the scorecard's grouped reasons. FinalReviewFixOnly selects the fix-task rate subset.</summary>
public sealed record ReliabilityCaseQuery(MetricsQuery Filter, ReliabilityFigure Figure,
    ReliabilityBasis Basis = ReliabilityBasis.All, int? IsoYear = null, int? IsoWeek = null,
    bool FinalReviewFixOnly = false, string? Source = null, string? Reason = null,
    string? State = null, string? LegacyCause = null, ReliabilityCaseSort Sort = ReliabilityCaseSort.Default,
    int Page = 1, int PageSize = 50);

/// <summary>Null TaskNumber opens the run; otherwise open that numbered task, including replaced tasks.</summary>
public sealed record ReliabilityCaseTarget(long RunId, int? TaskNumber);

public enum ReliabilityEvidenceKind { Feedback, Execution, Review, ReviewFinding }

/// <summary>For a finding, FindingIndex is its zero-based position in the persisted review.</summary>
public sealed record ReliabilityEvidenceRef(ReliabilityEvidenceKind Kind, long Id, int? FindingIndex = null);

public sealed record ReliabilityBlockingFindingDto(int? TaskNumber, long ReviewId, int FindingIndex,
    string Problem, string? File, int? Line, string? Rule, string? Criterion);

/// <summary>Attempts is the distinct outer attempt count when known; ObservedAttempts is the count
/// of valid outer attempt identities for an attributable start, even if incomplete. LegacyAttemptContribution
/// is the scorecard's highest non-limited implement attempt, present only for legacy committed-task value cases.</summary>
public sealed record ReliabilityCaseDto(ReliabilityCaseTarget Target, int? Attempts, int? ObservedAttempts, int? FixRound,
    int ReplanDecisions, string Outcome, bool Reported, ReliabilityBlockingFindingDto? LatestBlockingFinding,
    ReliabilityEvidenceRef? Evidence, int? LegacyAttemptContribution = null, bool LatestBlockingFindingUnavailable = false);

/// <summary>One-based pages, with the effective page size in Query. Keep the query when following NextPage.</summary>
public sealed record ReliabilityCasePageDto(ReliabilityCaseQuery Query, IReadOnlyList<ReliabilityCaseDto> Cases,
    int TotalCases, int? PreviousPage, int? NextPage);
