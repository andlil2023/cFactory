using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;
using Microsoft.AspNetCore.SignalR;

namespace CFactory.Host;

internal static class TaskTimelineMapper
{
    public static Task<TaskTimelineDto?> GetLinkedAsync(ITaskTimelineReader? reader, DtoMapper mapper, TaskTimelineQuery? query)
    {
        if (query is not { RunId: > 0, TaskNumber: > 0 }) throw new HubException("A positive run ID and task number are required.");
        if (reader is null) throw new HubException(ReliabilityMapper.Unavailable);
        return LoadAsync(reader, mapper, query);
    }

    public static async Task<TaskTimelineDto?> LoadAsync(ITaskTimelineReader reader, DtoMapper mapper, TaskTimelineQuery query)
    {
        if (await reader.LoadTaskTimelineAsync(query.RunId, query.TaskNumber) is not { } stored) return null;
        var events = new List<TaskTimelineEventDto>();
        var seenReviewAttempts = new HashSet<int>();
        var progress = new TaskFeedbackProgress(stored);
        foreach (var execution in stored.TaskExecutions.OrderBy(e => e.Id))
        {
            int? attempt = execution.Attempt > 0 ? execution.Attempt : null;
            if (execution.Stage == "implement") seenReviewAttempts.Clear();
            // A second dispatch under the same known outer attempt is observable. Do not infer why it reran or
            // use dispatch/execution success as a verdict. A fresh implement dispatch starts a new scope.
            var kind = execution.Stage switch
            {
                "implement" => TaskTimelineEventKind.OuterImplement,
                "implement-repair" => TaskTimelineEventKind.VerificationRepair,
                ReviewCheck.StepName when execution.Role == ReviewCheck.Role =>
                    attempt is int n && !seenReviewAttempts.Add(n) ? TaskTimelineEventKind.RepeatReviewDispatch : TaskTimelineEventKind.ReviewDispatch,
                _ => TaskTimelineEventKind.OtherExecution,
            };
            events.Add(new(kind, execution.Id, execution.StartedAt, attempt, Execution: mapper.ToDto(execution))
            { Progress = kind == TaskTimelineEventKind.OuterImplement && execution.Role == "implement" && stored.Task.FixRound is null
                ? progress.For(execution) : null });
        }
        foreach (var row in stored.Feedback)
        {
            var f = row.Feedback;
            var feedback = f is null ? null : new AttemptFeedbackDto(row.Step, f.Attempt, f.Source, f.Reason,
                f.Summary, f.DisplayDetails, f.ChangedFiles, query.TaskNumber);
            events.Add(new(f?.Source == ReviewCheck.HandoffSource ? TaskTimelineEventKind.HandoffFeedback : TaskTimelineEventKind.Feedback,
                row.Id, row.At, f is { Attempt: > 0 } ? f.Attempt : null, Feedback: feedback, FeedbackReviewExecutionId: f?.ReviewExecutionId));
        }
        events.AddRange(stored.TaskReviews.Select(r => new TaskTimelineEventDto(TaskTimelineEventKind.Review,
            r.Id, r.At, r.Attempt, Review: ToDto(r))));

        var task = stored.Task;
        return new(query, task.Title, task.Plan, task.State.ToString(), task.FixRound,
            [.. events.OrderBy(e => e.At is null).ThenBy(e => e.At).ThenBy(e => e.Kind).ThenBy(e => e.Id)],
            [.. stored.ReplanDispatches.Select(mapper.ToDto)],
            [.. stored.ReplanDecisions.Select(r => new TaskTimelineReplanDto(r.ExecutionId, mapper.ToDto(r)))],
            [.. stored.OperatorRetries.Select(i => new TaskTimelineRetryDto(i.Id, i.At, i.Note))],
            [.. stored.PanelRouting.Select(r => new TaskTimelineRoutingDto(r.ExecutionId, r.Routing is { } routing
                ? new(routing.Round, [.. routing.Decisions.Select(d => new ReviewerSelectionDto(d.Name, d.Selected, d.Reason))]) : null))],
            [.. stored.PanelReviews.OrderBy(r => r.Round).ThenBy(r => r.Id).Select(ToDto)],
            stored.ReadSatisfaction() is { } satisfaction
                ? new(satisfaction.ReviewExecutionId, satisfaction.Candidate,
                    [.. satisfaction.Proposal.Select(ToDto)], [.. satisfaction.IndependentEvidence.Select(ToDto)])
                : null) { FindingOwners = progress.Owners(), CommittedCandidate = task.State == TaskState.Done ? task.CommitSha : null };
    }

    private static TaskTimelineCriterionEvidenceDto ToDto(RecordedCriterionEvidence e) => new(e.Criterion, e.File, e.Line,
        e.Observation, e.Verification, e.VerificationFile, e.VerificationLine, e.Command);

    private static TaskTimelineReviewDto ToDto(TaskTimelineReview r) => new(r.Id, r.ExecutionId, r.At, r.Attempt,
        r.Reviewer, r.Round, r.Verdict, r.Summary, r.Findings?.Select(f => new ReviewFindingDto(
            f.Severity.ToString().ToLowerInvariant(), f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion, Origin: f.Origin)).ToList());
}
