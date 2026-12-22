namespace CFactory.Core.Metrics;

/// <summary>Ordinary review evidence only. Null fields mean the corresponding evidence was unreadable.</summary>
public sealed record ReliabilityOrdinaryReview(long Id, long ExecutionId, int TaskNumber, DateTimeOffset? At,
    bool? Approved, IReadOnlyList<ReviewFinding>? Findings)
{
    public int? Attempt { get; init; }
    public bool HasMatchingExecution { get; init; }
    /// <summary>Includes ordinary rows with invalid or missing task attribution on the same execution.</summary>
    public bool HasConflictingExecutionRows { get; init; }
}

/// <summary>Review findings displayed in run context, not part of task repair history.</summary>
public sealed record ReliabilityRunReview(long Id, DateTimeOffset? At, IReadOnlyList<ReviewFinding>? Findings);

public enum ReliabilityBlockerResolution { Unavailable }

public sealed record ReliabilityRepairFinding(long ReviewId, int FindingIndex, ReviewFinding Finding, bool? HistoricalRepeat)
{
    public long ExecutionId { get; init; }
    public bool IsBlocking => Finding.Severity == RuleSeverity.Must;
    public bool RecordedUnresolved => IsBlocking && Finding.Origin == "unresolved";
    public bool RecordedRegression => IsBlocking && Finding.Origin == "regression";

    // The legacy measure has no individual resolution verdict. First-repair observations are
    // counted separately against the originating blocker and its next repair.
    public ReliabilityBlockerResolution? Resolution => IsBlocking ? ReliabilityBlockerResolution.Unavailable : null;
}

/// <summary>
/// ClearsTaskReview marks the dated approval that establishes a clearance in the known review order.
/// If attribution is uncertain, this is evidence for the clearance, not proof of which approval first cleared it.
/// </summary>
public sealed record ReliabilityRepairReview(long ReviewId, bool ClearsTaskReview, bool FindingsAvailable,
    IReadOnlyList<ReliabilityRepairFinding> Findings, bool ClearanceAttributionUncertain)
{
    public IEnumerable<ReliabilityRepairFinding> BlockingFindings => Findings.Where(f => f.IsBlocking);
}

public sealed record ReliabilityTaskRepair(long RunId, int TaskNumber, IReadOnlyList<ReliabilityRepairReview> Reviews,
    ReliabilityRepairFinding? LatestRecordedBlockingFinding)
{
    public static IEnumerable<ReliabilityTaskRepair> Project(ReliabilityRunEvidence evidence)
    {
        var attributed = evidence.ExactlyNumberedTasks.Select(t => t.Number).ToHashSet();
        foreach (var task in evidence.OrdinaryReviews.Where(r => attributed.Contains(r.TaskNumber)).GroupBy(r => r.TaskNumber))
        {
            var undated = task.Where(r => !r.At.HasValue).ToArray();
            var blockerOrderKnown = !undated.Any(r => r.Findings is null || HasBlocker(r));
            var priorBlockers = new List<ReviewFinding>();
            var reviews = new List<ReliabilityRepairReview>();
            var ambiguousExecutions = task.GroupBy(r => r.ExecutionId)
                .Where(g => g.Any(CleanApproval) && !g.All(CleanApproval)).Select(g => g.Key).ToHashSet();
            bool CanClear(ReliabilityOrdinaryReview review) => CleanApproval(review) &&
                !ambiguousExecutions.Contains(review.ExecutionId);
            // A dated rejection followed by a dated clean approval establishes a clearance.
            // An undated clean approval could have cleared that rejection first, but cannot undo the event.
            var hasUndatedApproval = undated.Any(CanClear);
            var awaitingClearance = false;
            var priorFindingsAvailable = true;
            ReliabilityRepairFinding? latest = null;
            foreach (var review in task.OrderBy(r => r.At).ThenBy(r => r.Id))
            {
                var projected = new List<ReliabilityRepairFinding>();
                var findings = review.Findings;
                if (findings is not null)
                {
                    for (var index = 0; index < findings.Count; index++)
                    {
                        var finding = findings[index];
                        bool? repeat = null;
                        if (review.At.HasValue && priorBlockers.Any(b => ReviewFindingHistory.Matches(finding, b)))
                            repeat = true;
                        else if (review.At.HasValue
                            ? priorFindingsAvailable && !CouldHaveMatchingBlocker(undated, review.Id, finding)
                            : !CouldHaveMatchingBlocker(task, review.Id, finding))
                            repeat = false;

                        // Stored history may include other tasks. Recompute it for all current severities,
                        // while retaining origin as recorded evidence, not as a resolution verdict.
                        projected.Add(new(review.Id, index, finding with { History = null }, repeat) { ExecutionId = review.ExecutionId });
                    }
                }

                var clears = false;
                if (review.At.HasValue)
                {
                    var firstBlocker = projected.FirstOrDefault(f => f.IsBlocking);
                    if (blockerOrderKnown && firstBlocker is not null) latest = firstBlocker;
                    // A sibling finding in the same verdict is not historical evidence.
                    priorBlockers.AddRange(projected.Where(f => f.IsBlocking).Select(f => f.Finding));
                    priorFindingsAvailable &= findings is not null;
                    clears = awaitingClearance && CanClear(review);
                    if (clears) awaitingClearance = false;
                    else if (review.Approved == false || firstBlocker is not null) awaitingClearance = true;
                }
                reviews.Add(new(review.Id, clears, findings is not null, projected, clears && hasUndatedApproval));
            }
            yield return new(evidence.Legacy.Run.Id, task.Key, reviews, latest);
        }
    }

    private static bool CouldHaveMatchingBlocker(IEnumerable<ReliabilityOrdinaryReview> reviews, long currentId, ReviewFinding finding) =>
        reviews.Any(r => r.Id != currentId && (r.Findings is null || r.Findings.Any(b =>
            b.Severity == RuleSeverity.Must && ReviewFindingHistory.Matches(finding, b))));

    private static bool HasBlocker(ReliabilityOrdinaryReview review) =>
        review.Findings?.Any(f => f.Severity == RuleSeverity.Must) == true;

    private static bool CleanApproval(ReliabilityOrdinaryReview review) =>
        review.Approved == true && review.Findings is not null && !HasBlocker(review);
}

/// <summary>Independent finding and review counts; a repeat can also have a recorded origin.</summary>
public sealed record ReliabilityRepairMetrics(int BlockingFindings, int RecordedUnresolvedFindings, int RecordedRegressionFindings,
    int HistoricalRepeats, int TaskReviewClearances, int BlockerResolutionUnavailable, int UnreadableFindingReviews,
    int ClearancesWithUncertainAttribution, int FirstRepairEvaluableFindings = 0,
    int FirstRepairUnresolvedFindings = 0, int FirstRepairUnknownFindings = 0)
{
    public static ReliabilityRepairMetrics Count(IEnumerable<ReliabilityTaskRepair> tasks)
    {
        int blockers = 0, unresolved = 0, regressions = 0, repeats = 0, cleared = 0, unavailable = 0, unreadable = 0;
        int uncertainAttribution = 0;
        foreach (var review in tasks.SelectMany(task => task.Reviews))
        {
            if (review.ClearsTaskReview)
            {
                cleared++;
                if (review.ClearanceAttributionUncertain) uncertainAttribution++;
            }
            if (!review.FindingsAvailable) unreadable++;
            foreach (var finding in review.Findings)
            {
                if (finding.HistoricalRepeat == true) repeats++;
                if (!finding.IsBlocking) continue;
                blockers++;
                if (finding.RecordedUnresolved) unresolved++;
                if (finding.RecordedRegression) regressions++;
                if (finding.Resolution == ReliabilityBlockerResolution.Unavailable) unavailable++;
            }
        }
        return new(blockers, unresolved, regressions, repeats, cleared, unavailable, unreadable, uncertainAttribution);
    }

    internal ReliabilityRepairMetrics Add(ReliabilityRepairMetrics other) => new(
        BlockingFindings + other.BlockingFindings, RecordedUnresolvedFindings + other.RecordedUnresolvedFindings,
        RecordedRegressionFindings + other.RecordedRegressionFindings, HistoricalRepeats + other.HistoricalRepeats,
        TaskReviewClearances + other.TaskReviewClearances, BlockerResolutionUnavailable + other.BlockerResolutionUnavailable,
        UnreadableFindingReviews + other.UnreadableFindingReviews,
        ClearancesWithUncertainAttribution + other.ClearancesWithUncertainAttribution,
        FirstRepairEvaluableFindings + other.FirstRepairEvaluableFindings,
        FirstRepairUnresolvedFindings + other.FirstRepairUnresolvedFindings,
        FirstRepairUnknownFindings + other.FirstRepairUnknownFindings);
}
