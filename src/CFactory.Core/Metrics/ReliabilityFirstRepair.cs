namespace CFactory.Core.Metrics;

/// <summary>One first-review blocker, or an excluded history when FindingIndex is null.
/// Indices are zero-based in the stored findings array, not the Must-only checklist ordinal.</summary>
public sealed record ReliabilityFirstRepairCase(long RunId, int? TaskNumber, long? ReviewId,
    long? ReviewExecutionId, int? FindingIndex, string Disposition, long? RepairExecutionId = null,
    long? NextReviewId = null, long? NextReviewExecutionId = null, int? NextFindingIndex = null);

internal static class ReliabilityFirstRepair
{
    internal static IEnumerable<ReliabilityFirstRepairCase> Project(ReliabilityRunEvidence evidence)
    {
        var run = evidence.Legacy.Run.Id;
        var tasks = evidence.ExactlyNumberedTasks.Select(t => t.Number).ToHashSet();
        var executions = evidence.Legacy.Executions.ToDictionary(e => e.Id);
        var outer = evidence.OuterExecutions.ToLookup(e => e.TaskNumber);
        var reviewExecutions = executions.Values.Where(e => e.Stage == "review" && e.Role == "review" &&
            !evidence.ExecutionsWithInvalidTaskNumbers.Contains(e.Id)).ToLookup(e => e.Task);
        var duplicates = evidence.OrdinaryReviews.GroupBy(r => r.ExecutionId)
            .Where(g => g.Count() > 1 || g.Any(r => r.HasConflictingExecutionRows))
            .Select(g => g.Key).ToHashSet();
        foreach (var id in evidence.UnattributedOrdinaryReviewIds.Order())
            yield return new(run, null, id, null, null, "unattributed-review");

        foreach (var group in evidence.OrdinaryReviews.GroupBy(r => r.TaskNumber).OrderBy(g => g.Key))
        {
            var task = group.Key;
            if (!tasks.Contains(task))
            {
                foreach (var row in group.OrderBy(r => r.Id))
                    yield return new(run, null, row.Id, null, null, "unattributed-review");
                continue;
            }

            var history = group.ToArray();
            var first = history.Where(r => r.At.HasValue).MinBy(r => r.At);
            if (first is not { Attempt: { } attempt, HasMatchingExecution: true, Approved: not null, Findings: { } findings } ||
                duplicates.Contains(first.ExecutionId) || history.Any(r => r.Id != first.Id && (r.At == first.At ||
                    r.Attempt < attempt || (r.At is null && (r.Attempt is null || r.Attempt <= attempt)))) ||
                reviewExecutions[task].Any(e => e.Id < first.ExecutionId && e.Attempt < attempt))
            {
                yield return new(run, task, null, null, null, "first-review-unavailable");
                continue;
            }
            var hasBlockers = findings.Any(f => f.Severity == RuleSeverity.Must);
            if (first.Approved == hasBlockers)
            {
                yield return new(run, task, first.Id, first.ExecutionId, null, "first-review-unavailable");
                continue;
            }
            if (!hasBlockers) continue;

            // Choose the next outer pass before looking for its verdict. A missing, interrupted
            // or unreadable pass cannot be replaced with a verdict from a subsequent repair.
            var passes = outer[task].OrderBy(e => e.ExecutionId).ToArray();
            var source = passes.LastOrDefault(e => e.ExecutionId < first.ExecutionId);
            var nextPasses = passes.Where(e => e.ExecutionId > first.ExecutionId).Take(2).ToArray();
            var repair = nextPasses.FirstOrDefault();
            ReliabilityOrdinaryReview? next = null;
            string reason;
            if (source is null || source.Attempt != attempt) reason = "missing-source-attempt";
            else if (reviewExecutions[task].Any(e => e.Id < source.ExecutionId)) reason = "ambiguous-source-attempt";
            else if (repair is null) reason = "missing-repair";
            else if (repair.Attempt != (long)attempt + 1) reason = "ambiguous-repair";
            else if (executions[repair.ExecutionId].State is ExecutionState.Running or ExecutionState.Stopped or ExecutionState.Limited ||
                executions[repair.ExecutionId] is { State: ExecutionState.Failed, Error: "factory restarted" })
                reason = "interrupted-repair";
            else
            {
                var candidates = history.Where(r => r.ExecutionId > repair.ExecutionId &&
                    (nextPasses.Length == 1 || r.ExecutionId < nextPasses[1].ExecutionId)).Take(2).ToArray();
                next = candidates.Length == 1 ? candidates[0] : null;
                reason = candidates.Length > 1 || (next is not null && duplicates.Contains(next.ExecutionId)) ? "ambiguous-repair"
                    : next is not { HasMatchingExecution: true, Approved: not null, Findings: not null } ||
                        next.Attempt != repair.Attempt || !(next.At > first.At) ? "unavailable-repair-review"
                    : "no-linked-disposition";
            }

            var links = reason == "no-linked-disposition" && next!.Approved == false
                ? next.Findings!.Select((f, index) => (Finding: f, Index: index))
                    .Where(x => x.Finding.Severity == RuleSeverity.Must && x.Finding.Recheck?.PriorBlockerId is not null)
                    .ToLookup(x => x.Finding.Recheck!.PriorBlockerId)
                : null;
            var index = -1;
            foreach (var (id, _) in ReviewFeedback.Checklist(first.ExecutionId, findings))
            {
                index++;
                if (id is null) continue;
                var linked = links?[id].Take(2).ToArray();
                var disposition = reason;
                int? nextIndex = null;
                if (linked is { Length: > 1 }) disposition = "ambiguous-link";
                else if (linked is { Length: 1 } && linked[0].Finding is { Origin: "unresolved", Recheck: { } link } &&
                    !string.IsNullOrWhiteSpace(link.Trigger) && !string.IsNullOrWhiteSpace(link.Failure))
                {
                    disposition = "unresolved";
                    nextIndex = linked[0].Index;
                }
                // No persisted ordinary-review witness supports a positive individual resolution.
                yield return new(run, task, first.Id, first.ExecutionId, index, disposition,
                    repair?.ExecutionId, next?.Id, next?.ExecutionId, nextIndex);
            }
        }
    }
}
