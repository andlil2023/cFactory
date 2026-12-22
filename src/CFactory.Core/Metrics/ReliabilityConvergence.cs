namespace CFactory.Core.Metrics;

/// <summary>One Must observation, or an excluded review when FindingIndex is null. Indices address the stored findings array.</summary>
public sealed record ReliabilityRecurrenceCase(long RunId, int? TaskNumber, long ReviewId, long? ReviewExecutionId,
    int? FindingIndex, long? PriorReviewId, long? PriorReviewExecutionId, int? PriorFindingIndex, string Disposition);

/// <summary>One outer repair execution, not a correction dispatch or a finding-resolution verdict.</summary>
public sealed record ReliabilityRepairComparisonCase(long RunId, int? TaskNumber, long ExecutionId, long? PriorExecutionId,
    long? SourceReviewExecutionId, long? FeedbackId, long? PriorFeedbackId, string Disposition);

public sealed record ReliabilityConvergenceProjection(IReadOnlyList<ReliabilityRecurrenceCase> RecurrenceCases,
    IReadOnlyList<ReliabilityRepairComparisonCase> RepairCases);

/// <summary>Read-only, conservative evidence projection. Tree identity describes tracked candidate contents only.</summary>
public static class ReliabilityConvergence
{
    public static ReliabilityConvergenceProjection Project(ReliabilityRunEvidence evidence)
    {
        var run = evidence.Legacy.Run.Id;
        var ordinaryTasks = evidence.ExactlyNumberedTasks.Where(t => t.FixRound is null).Select(t => t.Number).ToHashSet();
        var panelTasks = evidence.ExactlyNumberedTasks.Where(t => t.FixRound is not null).Select(t => t.Number).ToHashSet();
        var executions = evidence.Legacy.Executions.ToLookup(e => e.Id);
        var reviews = evidence.OrdinaryReviews.ToLookup(r => r.ExecutionId);
        var recurrence = new List<ReliabilityRecurrenceCase>();
        var repairs = new List<ReliabilityRepairComparisonCase>();

        // Dispatches without verdicts remain in the order: a later readable row cannot bridge them.
        var histories = ordinaryTasks.ToDictionary(task => task, task => evidence.OrdinaryReviews
            .Where(r => r.TaskNumber == task).Select(r => r.ExecutionId)
            .Concat(evidence.Legacy.Executions.Where(e => e.Task == task && e.Stage == "review" && e.Role == "review" &&
                !evidence.ExecutionsWithInvalidTaskNumbers.Contains(e.Id)).Select(e => e.Id))
            .Distinct().Order().ToArray());

        AgentExecution? Execution(long id) => executions[id].Take(2).ToArray() is [var single] ? single : null;
        ReliabilityOrdinaryReview? Review(long id) => reviews[id].Take(2).ToArray() is [var single] ? single : null;
        bool ValidReview(ReliabilityOrdinaryReview row, int task)
        {
            var execution = Execution(row.ExecutionId);
            return row.TaskNumber == task && row.HasMatchingExecution && !row.HasConflictingExecutionRows &&
                reviews[row.ExecutionId].Count() == 1 && row is { Attempt: > 0, At: not null, Approved: not null, Findings: not null } &&
                execution is { Stage: "review", Role: "review", State: ExecutionState.Succeeded, FinishedAt: not null } &&
                execution.RunId == run && execution.Task == task && execution.Attempt == row.Attempt &&
                !evidence.ExecutionsWithInvalidTaskNumbers.Contains(execution.Id) &&
                execution.FinishedAt >= execution.StartedAt && row.At >= execution.StartedAt && row.At <= execution.FinishedAt &&
                row.Approved != row.Findings.Any(f => f.Severity == RuleSeverity.Must);
        }

        foreach (var id in evidence.UnattributedOrdinaryReviewIds.Order())
            recurrence.Add(new(run, null, id, null, null, null, null, null, "unattributed-review"));
        foreach (var row in evidence.OrdinaryReviews.OrderBy(r => r.ExecutionId).ThenBy(r => r.Id))
        {
            if (panelTasks.Contains(row.TaskNumber)) continue;
            if (!ordinaryTasks.Contains(row.TaskNumber))
            {
                recurrence.Add(new(run, null, row.Id, row.ExecutionId, null, null, null, null, "unattributed-review"));
                continue;
            }
            var history = histories[row.TaskNumber];
            var position = Array.IndexOf(history, row.ExecutionId);
            var priorId = position > 0 ? (long?)history[position - 1] : null;
            var prior = priorId.HasValue ? Review(priorId.Value) : null;
            if (!ValidReview(row, row.TaskNumber))
            {
                recurrence.Add(new(run, row.TaskNumber, row.Id, row.ExecutionId, null, prior?.Id, priorId, null, "unavailable-review"));
                continue;
            }
            // A first review is not a recurrence population. Approval makes no individual resolution observations.
            if (priorId is null || row.Approved == true) continue;
            var findings = row.Findings!;
            var validPrior = prior is not null && ValidReview(prior, row.TaskNumber) && prior.At < row.At && prior.Attempt < row.Attempt;
            var targets = validPrior ? Checklist(prior!).ToDictionary(x => x.Id, x => x.Index, StringComparer.Ordinal) : [];
            var links = findings.Where(f => f.Severity == RuleSeverity.Must && f.Recheck?.PriorBlockerId is not null)
                .ToLookup(f => f.Recheck!.PriorBlockerId, StringComparer.Ordinal);
            for (var index = 0; index < findings.Count; index++)
            {
                var finding = findings[index];
                if (finding.Severity != RuleSeverity.Must) continue;
                string disposition;
                int? priorIndex = null;
                if (!validPrior) disposition = "unavailable-predecessor";
                else if (finding.Recheck is not { } link || string.IsNullOrWhiteSpace(link.PriorBlockerId) ||
                    !targets.TryGetValue(link.PriorBlockerId, out var target))
                    disposition = "no-linked-disposition";
                else if (links[link.PriorBlockerId].Count() != 1) disposition = "ambiguous-link";
                else if (finding.Origin != "unresolved" || string.IsNullOrWhiteSpace(link.Trigger) || string.IsNullOrWhiteSpace(link.Failure))
                    disposition = "no-linked-disposition";
                else
                {
                    disposition = "linked-recurrence";
                    priorIndex = target;
                }
                recurrence.Add(new(run, row.TaskNumber, row.Id, row.ExecutionId, index, prior?.Id, priorId, priorIndex, disposition));
            }
        }

        var outer = evidence.OuterExecutions.ToLookup(e => e.TaskNumber);
        // StoredFeedback has no run column: feedback is scoped by IReliabilityReader, as in the other projections.
        var feedback = evidence.FeedbackRows.OrderBy(r => r.Id).ToArray();
        bool Reservation(ReliabilityFeedbackRow row) => row.HasExactTaskNumber && row.PersistedAttempt is > 0 &&
            row.PersistedAttempt == row.Stored.Feedback.Attempt && row.Stored.Feedback is
            { Source: "task-review-handoff", Reason: "handoff-correction-requested" };
        bool Handoff(ReliabilityFeedbackRow row, long source) => row.Stored.Feedback is
            { Source: "task-review-handoff", Reason: "blocked-handoff" or "unfinished-handoff" } f && f.ReviewExecutionId == source;
        (ReliabilityFeedbackRow? Row, string? Error) Terminal(ReliabilityOuterExecution pass, long source)
        {
            var rows = feedback.Where(r => r.HasExactTaskNumber && r.Stored.Task == pass.TaskNumber &&
                r.Stored.Step == "implement" && r.PersistedAttempt == pass.Attempt && !Reservation(r)).ToArray();
            var matches = rows.Where(r => r.Stored.Feedback.Attempt == r.PersistedAttempt && Handoff(r, source)).Take(2).ToArray();
            if (matches.Length != 1) return (null, "unmatched-feedback");
            return rows[^1].Id != matches[0].Id ? (matches[0], "intervening-rejection") : (matches[0], null);
        }
        bool FinishedFailure(ReliabilityOuterExecution pass, out AgentExecution? execution)
        {
            execution = Execution(pass.ExecutionId);
            return execution is { Stage: "implement", State: ExecutionState.Failed, FinishedAt: not null } &&
                execution.Error != "factory restarted" && execution.RunId == run && execution.Task == pass.TaskNumber &&
                execution.Attempt == pass.Attempt && !evidence.ExecutionsWithInvalidTaskNumbers.Contains(execution.Id) &&
                execution.FinishedAt >= execution.StartedAt;
        }

        foreach (var pass in evidence.OuterExecutions.OrderBy(e => e.ExecutionId))
        {
            if (pass.TaskNumber is { } panelTask && panelTasks.Contains(panelTask)) continue;
            var history = pass.TaskNumber is { } task && histories.TryGetValue(task, out var found) ? found : [];
            var sourceId = history.Where(id => id < pass.ExecutionId).Select(id => (long?)id).LastOrDefault();
            if (sourceId is null && !(pass.Attempt > 1)) continue;
            var source = sourceId.HasValue ? Review(sourceId.Value) : null;
            var passes = outer[pass.TaskNumber].OrderBy(p => p.ExecutionId).ToArray();
            var prior = passes.LastOrDefault(p => p.ExecutionId < pass.ExecutionId);
            ReliabilityFeedbackRow? currentFeedback = null, priorFeedback = null;
            var reason = Compare();
            repairs.Add(new(run, pass.TaskNumber is { } number && ordinaryTasks.Contains(number) ? number : null,
                pass.ExecutionId, prior?.ExecutionId, sourceId, currentFeedback?.Id, priorFeedback?.Id, reason));

            string Compare()
            {
                if (sourceId is null) return "missing-source-review";
                if (source is null || !ValidReview(source, pass.TaskNumber!.Value) || source.Approved != false)
                    return "unavailable-source-review";
                if (pass.Attempt is not > 0 || passes.Count(p => p.Attempt == pass.Attempt) != 1)
                    return "ambiguous-attempt";
                if (!FinishedFailure(pass, out var currentExecution)) return "interrupted-repair";
                if (!(source.At <= currentExecution!.StartedAt) || !(source.Attempt < pass.Attempt))
                    return "unavailable-source-review";
                var currentTerminal = Terminal(pass, sourceId.Value);
                currentFeedback = currentTerminal.Row;
                if (currentTerminal.Error is { } currentError) return currentError;
                if (prior is null || prior.ExecutionId <= sourceId ||
                    history.Any(id => id > prior.ExecutionId && id < pass.ExecutionId)) return "missing-prior-repair";
                if (prior.Attempt is not > 0 || pass.Attempt != (long)prior.Attempt + 1 ||
                    passes.Count(p => p.Attempt == prior.Attempt) != 1) return "ambiguous-attempt";
                if (!FinishedFailure(prior, out var priorExecution) || priorExecution!.FinishedAt > currentExecution.StartedAt)
                    return "interrupted-repair";
                if (!(source.At <= priorExecution.StartedAt) || !(source.Attempt < prior.Attempt))
                    return "unavailable-source-review";
                var priorTerminal = Terminal(prior, sourceId.Value);
                priorFeedback = priorTerminal.Row;
                if (priorTerminal.Error is { } priorError) return priorError;
                if (currentFeedback!.Id <= priorFeedback!.Id || feedback.Any(r => r.HasExactTaskNumber && r.Stored.Step == "implement" &&
                    r.Stored.Task == pass.TaskNumber && r.Id > priorFeedback.Id && r.Id < currentFeedback.Id && !Reservation(r)))
                    return "intervening-rejection";
                var expected = Checklist(source).Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                var current = currentFeedback.Stored.Feedback;
                var previous = priorFeedback.Stored.Feedback;
                if (!CompleteOpenSet(current, expected) || !CompleteOpenSet(previous, expected)) return "incomplete-open-set";
                if (string.IsNullOrWhiteSpace(current.BlockedCandidateTree) || string.IsNullOrWhiteSpace(previous.BlockedCandidateTree))
                    return "missing-snapshot";
                var unchanged = current.BlockedCandidateTree == previous.BlockedCandidateTree;
                if (!ConsistentComparison(previous) || !ConsistentComparison(current) ||
                    (previous.Reason == "blocked-handoff" && current.Reason == "blocked-handoff" && current.BlockedComparison is null) ||
                    (current.BlockedComparison == "unchanged" && !unchanged) ||
                    (current.BlockedComparison is "changed" or "unavailable" && unchanged) ||
                    (unchanged && !string.IsNullOrWhiteSpace(current.BlockedRepairDelta))) return "contradictory-comparison";
                return unchanged ? "unchanged-candidate" : "changed-candidate";
            }
        }
        return new(recurrence, repairs);
    }

    private static IEnumerable<(string Id, int Index)> Checklist(ReliabilityOrdinaryReview review) =>
        ReviewFeedback.Checklist(review.ExecutionId, review.Findings!).Select((item, index) => (item.Id, Index: index))
            .Where(item => item.Id is not null).Select(item => (item.Id!, item.Index));

    private static bool CompleteOpenSet(AttemptFeedback feedback, HashSet<string> expected)
    {
        var blocked = feedback.BlockedIds ?? [];
        var unfinished = feedback.UnfinishedIds ?? [];
        // The blocked producer persists only blocked IDs, not mixed unfinished IDs from its display text.
        if (feedback.Reason == "blocked-handoff" ? blocked.Count == 0 || unfinished.Count != 0 :
            unfinished.Count == 0 || blocked.Count != 0) return false;
        var open = blocked.Concat(unfinished).ToArray();
        return expected.Count > 0 && open.All(id => !string.IsNullOrWhiteSpace(id)) &&
            open.Distinct(StringComparer.Ordinal).Count() == open.Length && expected.SetEquals(open);
    }

    private static bool ConsistentComparison(AttemptFeedback feedback) => feedback.BlockedComparison switch
    {
        null or "unavailable" or "unchanged" => string.IsNullOrWhiteSpace(feedback.BlockedRepairDelta),
        "changed" => !string.IsNullOrWhiteSpace(feedback.BlockedRepairDelta),
        _ => false,
    };
}
