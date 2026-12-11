namespace CFactory.Contracts;

public sealed record TaskTimelineQuery(long RunId, int TaskNumber);

public enum TaskTimelineEventKind { OuterImplement, VerificationRepair, ReviewDispatch, RepeatReviewDispatch, OtherExecution, Feedback, HandoffFeedback, Review }

/// <summary>Exactly one payload by Kind. A feedback event with an unreadable payload still has a row ID.</summary>
public sealed record TaskTimelineEventDto(TaskTimelineEventKind Kind, long Id, DateTimeOffset? At, int? Attempt,
    ExecutionDto? Execution = null, AttemptFeedbackDto? Feedback = null, long? FeedbackReviewExecutionId = null,
    TaskTimelineReviewDto? Review = null)
{
    public TaskAttemptProgressDto? Progress { get; init; }
}

/// <summary>Local evidence for an outer attempt including its inner repairs. Missing evidence is unknown.</summary>
public sealed record TaskAttemptProgressDto(bool? Prepared, string Dispatch, IReadOnlyList<string> PriorFindingIds,
    IReadOnlyList<string> ReportedBlockedIds, string Candidate, IReadOnlyList<TaskPassChecksDto> RecordedChecks,
    string? ReviewVerdict);
public sealed record TaskPassChecksDto(long FeedbackId, int Passed, int Failed);
public sealed record TaskFindingOwnerDto(string FindingId, int? LatestPlanOwner, long? SourceReviewId);

public sealed record TaskTimelineReviewDto(long Id, long ExecutionId, DateTimeOffset? At, int? Attempt,
    string? Reviewer, int? Round, string? Verdict, string Summary, IReadOnlyList<ReviewFindingDto>? Findings);

public sealed record TaskTimelineReplanDto(long ExecutionId, ReplanDto Decision);
public sealed record TaskTimelineRetryDto(long Id, DateTimeOffset At, string? Note);
public sealed record TaskTimelineRoutingDto(long ExecutionId, ReviewRoutingRoundDto? Routing);

public sealed record TaskTimelineSatisfactionDto(long ReviewExecutionId, string Candidate,
    IReadOnlyList<TaskTimelineCriterionEvidenceDto> Proposal, IReadOnlyList<TaskTimelineCriterionEvidenceDto> IndependentEvidence);

public sealed record TaskTimelineCriterionEvidenceDto(string Criterion, string File, int Line, string Observation,
    string Verification, string? VerificationFile, int? VerificationLine, string? Command);

/// <summary>Events describe the exact numbered task. Replans, retries and final panels are run-level context.</summary>
public sealed record TaskTimelineDto(TaskTimelineQuery Target, string Title, int Plan, string State, int? FixRound,
    IReadOnlyList<TaskTimelineEventDto> Events, IReadOnlyList<ExecutionDto> ReplanDispatches,
    IReadOnlyList<TaskTimelineReplanDto> ReplanDecisions, IReadOnlyList<TaskTimelineRetryDto> OperatorRetries,
    IReadOnlyList<TaskTimelineRoutingDto> PanelRouting, IReadOnlyList<TaskTimelineReviewDto> PanelReviews,
    TaskTimelineSatisfactionDto? AlreadySatisfied = null)
{
    public IReadOnlyList<TaskFindingOwnerDto>? FindingOwners { get; init; }
    public string? CommittedCandidate { get; init; }
}
