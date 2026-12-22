namespace CFactory.Contracts;

/// <summary>Safe references to an ordinary-review finding observation or an excluded review (null FindingIndex).</summary>
public sealed record ReliabilityRecurrenceCaseDto(long RunId, int? TaskNumber, long ReviewId, long? ReviewExecutionId,
    int? FindingIndex, long? PriorReviewId, long? PriorReviewExecutionId, int? PriorFindingIndex, string Disposition);

/// <summary>One outer repair execution, never a correction dispatch or reservation. No candidate contents are exported.</summary>
public sealed record ReliabilityRepairComparisonCaseDto(long RunId, int? TaskNumber, long ExecutionId,
    long? PriorExecutionId, long? SourceReviewExecutionId, long? FeedbackId, long? PriorFeedbackId, string Disposition);

/// <summary>Recurrence counts are finding observations, exclusions are review rows, and repair counts are outer executions.
/// Same candidate plus complete unchanged open obligations is a narrower evidence population than recurrence.
/// ChangedCandidateAttempts measures candidate state, not semantic progress or resolution. All counts and reason
/// dictionaries cover the full selection; case arrays are bounded samples and are empty on the compact link.</summary>
public sealed record ReliabilityConvergenceDto(int LinkedRecurringFindings, int UnknownRecurrenceFindings,
    int ExcludedRecurrenceReviews, int RepairAttempts, int UnchangedCandidateAttempts, int ChangedCandidateAttempts,
    int UnknownRepairAttempts, IReadOnlyDictionary<string, int> UnknownRecurrenceByReason,
    IReadOnlyDictionary<string, int> ExcludedReviewsByReason, IReadOnlyDictionary<string, int> UnknownRepairsByReason)
{
    public IReadOnlyList<ReliabilityRecurrenceCaseDto> RecurrenceCases { get; init; } = [];
    public IReadOnlyList<ReliabilityRepairComparisonCaseDto> RepairCases { get; init; } = [];
    public int TotalRecurrenceCases => LinkedRecurringFindings + UnknownRecurrenceFindings + ExcludedRecurrenceReviews;
    public bool RecurrenceCasesTruncated => RecurrenceCases.Count < TotalRecurrenceCases;
    public bool RepairCasesTruncated => RepairCases.Count < RepairAttempts;
    internal static ReliabilityConvergenceDto Empty { get; } = new(0, 0, 0, 0, 0, 0, 0,
        new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>());
}
