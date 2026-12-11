using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Metrics;

namespace CFactory.Host;

// A read projection over an exact numbered task. Never infer finding resolution from similar prose,
// an agent's dispositions, a green command, or a later panel verdict.
internal sealed class TaskFeedbackProgress(TaskTimelineEvidence stored)
{
    private readonly Dictionary<long, RequestPolicyReceipt> receipts = stored.ImplementationReceipts.ToDictionary(r => r.ExecutionId);
    private readonly ILookup<long, TaskTimelineReview> reviews = stored.TaskReviews.ToLookup(r => r.ExecutionId);
    private readonly Dictionary<long, AgentExecution> executions = stored.TaskExecutions.ToDictionary(e => e.Id);

    private TaskTimelineReview? LinkedReview(long? id) => id is long n && reviews[n].Count() == 1 &&
        executions.GetValueOrDefault(n) is { Stage: "review", Role: "review", State: ExecutionState.Succeeded } e &&
        reviews[n].First().Attempt == e.Attempt ? reviews[n].First() : null;

    public TaskFindingOwnerDto[] Owners()
    {
        var assigned = (stored.Task.AssignedBlockers ?? []).Select(b => b.Id);
        var original = stored.TaskReviews.Where(r => LinkedReview(r.ExecutionId) == r)
            .SelectMany(r => r.BlockerIds.Select(id => (id, r.Id))).ToDictionary(p => p.id, p => p.Id);
        return original.Keys.Concat(assigned).Distinct().Order(StringComparer.Ordinal).Select(id =>
        {
            var owners = stored.LatestAssignments.GetValueOrDefault(id);
            var hasSource = original.TryGetValue(id, out var source);
            int? owner = owners is [var only] ? only : owners is null && stored.Task.Plan == stored.LatestPlan &&
                stored.Task.State != TaskState.Replaced && hasSource ? stored.Task.Number : null;
            return new TaskFindingOwnerDto(id, owner, hasSource ? source : null);
        }).ToArray();
    }

    public TaskAttemptProgressDto For(AgentExecution outer)
    {
        var receipt = receipts.GetValueOrDefault(outer.Id);
        var dispatch = receipt?.Dispatch switch
        {
            RequestDispatchEvidence.NotDispatched => "not dispatched",
            RequestDispatchEvidence.IntentRecorded => "intent recorded; dispatch unconfirmed",
            RequestDispatchEvidence.RunnerReturned => "runner returned locally",
            _ => "unknown"
        };
        // A restart/limit can produce two outer executions with the same attempt number. Feedback and
        // review rows do not identify their parent outer execution: don't guess which one produced them.
        var unique = outer.Attempt > 0 && stored.TaskExecutions.Count(e => e.Stage == "implement" && e.Attempt == outer.Attempt) == 1;
        var rows = stored.Feedback.Where(r => unique && r.Step == "implement" && r.Feedback?.Attempt == outer.Attempt).OrderBy(r => r.Id).ToArray();
        var previous = stored.Feedback.LastOrDefault(r => r.Step == "implement" && r.At <= outer.StartedAt &&
            r.Feedback is { Source: ReviewFeedback.Source, Reason: ReviewFeedback.Reason } f && f.Attempt < outer.Attempt);
        var source = LinkedReview(previous?.Feedback?.ReviewExecutionId);
        var prior = (stored.Task.AssignedBlockers ?? []).Select(b => b.Id).Concat(
            source is not null && source.Attempt == previous?.Feedback?.Attempt && source.ExecutionId < outer.Id ? source.BlockerIds : []).Distinct().ToArray();
        var blocked = rows.Where(r => r.Feedback is { Source: ReviewCheck.HandoffSource, Reason: ReviewCheck.BlockedHandoffReason })
            .Where(r => source is not null && source.ExecutionId < outer.Id && r.Feedback!.ReviewExecutionId == source.ExecutionId)
            .SelectMany(r => (r.Feedback!.BlockedIds ?? []).Intersect(source!.BlockerIds))
            .Distinct().ToArray();
        var latest = rows.LastOrDefault()?.Feedback;
        var candidate = latest switch
        {
            { Source: ReviewCheck.HandoffSource, Reason: ReviewCheck.BlockedHandoffReason, BlockedComparison: "changed" } => "changed since previous blocked candidate",
            { Source: ReviewCheck.HandoffSource, Reason: ReviewCheck.BlockedHandoffReason, BlockedComparison: "unchanged" } => "unchanged since previous blocked candidate",
            { Source: "implement", Reason: "no-changes" or "no-edit-after-lookup-miss" or "no-edit-after-denial" } => "no new edit observed",
            { ChangedFiles.Count: > 0 } => "worktree changes recorded; new edit unknown",
            _ => "unknown"
        };
        var checks = rows.Where(r => r.Feedback!.FactoryVerification is { Count: > 0 } v && v.All(c => c is not null))
            .Select(r => new TaskPassChecksDto(r.Id, r.Feedback!.FactoryVerification!.Count(c => c.Passed),
                r.Feedback.FactoryVerification!.Count(c => !c.Passed))).ToArray();
        var lastReview = stored.TaskReviews.Where(r => unique && r.Attempt == outer.Attempt && r.ExecutionId > outer.Id)
            .MaxBy(r => r.ExecutionId);
        var verdict = lastReview is not null && LinkedReview(lastReview.ExecutionId) == lastReview && lastReview.Findings is not null &&
            !(lastReview.Verdict == "approved" && lastReview.Findings.Any(f => f.Severity == RuleSeverity.Must))
            ? lastReview.Verdict : null;
        return new(receipt?.Prepared, dispatch, prior, blocked, candidate, checks, verdict);
    }
}
