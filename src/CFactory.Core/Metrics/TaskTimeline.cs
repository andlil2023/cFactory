namespace CFactory.Core.Metrics;

/// <summary>On-demand evidence for one persisted task number. Not part of aggregate loading.</summary>
public interface ITaskTimelineReader
{
    Task<TaskTimelineEvidence?> LoadTaskTimelineAsync(long runId, int taskNumber);
}

public sealed record TaskTimelineEvidence(PlanTask Task, IReadOnlyList<AgentExecution> TaskExecutions,
    IReadOnlyList<TaskTimelineFeedback> Feedback, IReadOnlyList<TaskTimelineReview> TaskReviews,
    IReadOnlyList<AgentExecution> ReplanDispatches, IReadOnlyList<Replan> ReplanDecisions,
    IReadOnlyList<Intervention> OperatorRetries, IReadOnlyList<TaskTimelineRouting> PanelRouting,
    IReadOnlyList<TaskTimelineReview> PanelReviews, IReadOnlySet<ReliabilitySatisfactionReview> SatisfactionReviews)
{
    public RecordedSatisfaction? ReadSatisfaction() => SatisfactionRecordReader.ReadEstablished(Task, SatisfactionReviews);
}

public sealed record TaskTimelineFeedback(long Id, DateTimeOffset At, string Step, AttemptFeedback? Feedback);

public sealed record TaskTimelineReview(long Id, long ExecutionId, DateTimeOffset? At, int? Attempt,
    string? Reviewer, int? Round, string? Verdict, string Summary, IReadOnlyList<ReviewFinding>? Findings);

/// <summary>A succeeded routing execution with a missing/unreadable snapshot has a null Routing.</summary>
public sealed record TaskTimelineRouting(long ExecutionId, ReviewerRoutingRound? Routing);
