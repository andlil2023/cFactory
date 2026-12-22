namespace CFactory.Core.Metrics;

/// <summary>One attempt-feedback row, retaining its persisted ID rather than deduplicating by attempt.</summary>
public sealed record ReliabilityFeedbackRow(long Id, StoredFeedback Stored, bool HasExactTaskNumber = true)
{
    /// <summary>Exact positive SQL attempt identity; null for an invalid persisted value.
    /// The default supports callers constructing already-validated evidence in memory.</summary>
    public int? PersistedAttempt { get; init; } = Stored.Feedback.Attempt;
}

public sealed record ReliabilityRejectionEvent(long FeedbackId, long RunId, int? TaskNumber, string Step,
    int Attempt, string Source, string Reason);

public sealed record ReliabilityExecutionIncident(long ExecutionId, long RunId, int? TaskNumber, string Stage,
    int Attempt, ExecutionState State);

public sealed record ReliabilityRejectionObservations(IReadOnlyList<ReliabilityRejectionEvent> FeedbackEvents,
    IReadOnlyList<ReliabilityExecutionIncident> ExecutionOnlyIncidents,
    IReadOnlyList<ReliabilityExecutionIncident> IncidentsWithAmbiguousFeedback)
{
    public static ReliabilityRejectionObservations Project(ReliabilityRunEvidence evidence)
    {
        var runId = evidence.Legacy.Run.Id;
        var taskNumbers = evidence.ExactlyNumberedTasks.Select(t => t.Number).ToHashSet();
        int? TaskTarget(int? number) => number is int task && task > 0 && taskNumbers.Contains(task) ? task : null;

        var events = evidence.FeedbackRows.Select(row => new ReliabilityRejectionEvent(row.Id, runId,
            row.HasExactTaskNumber ? TaskTarget(row.Stored.Task) : null, row.Stored.Step, row.Stored.Feedback.Attempt,
            row.Stored.Feedback.Source, row.Stored.Feedback.Reason)).ToList();

        // Feedback may link to the review execution, but not to the outer execution instance.
        // A retry can reuse the same step/task/attempt, so overlap alone cannot explain a row.
        var feedbackScopes = evidence.FeedbackRows.Select(row =>
            (row.Stored.Step, row.Stored.Task, row.Stored.Feedback.Attempt)).ToHashSet();
        var linkedReviews = evidence.FeedbackRows.Select(row => row.Stored.Feedback.ReviewExecutionId).ToHashSet();
        var executionOnly = new List<ReliabilityExecutionIncident>();
        var ambiguous = new List<ReliabilityExecutionIncident>();
        foreach (var execution in evidence.Legacy.Executions)
        {
            if (execution.State is not (ExecutionState.Failed or ExecutionState.Stopped or ExecutionState.Limited)) continue;
            if (linkedReviews.Contains(execution.Id)) continue;

            var exact = !evidence.ExecutionsWithInvalidTaskNumbers.Contains(execution.Id);
            var incident = new ReliabilityExecutionIncident(execution.Id, runId, exact ? TaskTarget(execution.Task) : null,
                execution.Stage, execution.Attempt, execution.State);
            // Stopped and Limited independently record interruptions. Earlier feedback in the
            // same attempt can describe a rejection before the interruption, not the interruption itself.
            if (execution.State == ExecutionState.Failed && feedbackScopes.Contains((execution.Stage, execution.Task, execution.Attempt)))
                ambiguous.Add(incident);
            else
                executionOnly.Add(incident);
        }
        return new(events, executionOnly, ambiguous);
    }
}

public sealed record ReliabilityRejectionCause(string Source, string Reason, int Events);

public sealed record ReliabilityIncidentCount(ExecutionState State, int ExecutionRows);

public sealed record ReliabilityRejectionMetrics(IReadOnlyList<ReliabilityRejectionCause> BySourceAndReason,
    IReadOnlyList<ReliabilityIncidentCount> ExecutionOnlyByState,
    IReadOnlyList<ReliabilityIncidentCount> AmbiguousFeedbackByState)
{
    public static ReliabilityRejectionMetrics Count(IEnumerable<ReliabilityRejectionObservations> runs) => new(
        runs.SelectMany(r => r.FeedbackEvents).GroupBy(e => (e.Source, e.Reason))
            .OrderBy(g => g.Key.Source, StringComparer.Ordinal).ThenBy(g => g.Key.Reason, StringComparer.Ordinal)
            .Select(g => new ReliabilityRejectionCause(g.Key.Source, g.Key.Reason, g.Count())).ToList(),
        CountByState(runs.SelectMany(r => r.ExecutionOnlyIncidents)),
        CountByState(runs.SelectMany(r => r.IncidentsWithAmbiguousFeedback)));

    private static IReadOnlyList<ReliabilityIncidentCount> CountByState(IEnumerable<ReliabilityExecutionIncident> incidents) =>
        incidents.GroupBy(e => e.State).OrderBy(g => g.Key)
            .Select(g => new ReliabilityIncidentCount(g.Key, g.Count())).ToList();
}
