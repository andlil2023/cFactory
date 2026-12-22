namespace CFactory.Core.Metrics;

/// <summary>One persisted ordinary task review on attempt one; null approval means an unreadable verdict.</summary>
public sealed record ReliabilityTaskReviewVerdict(int TaskNumber, bool? Approved);

/// <summary>One outer implement execution row. Null identities are missing or invalid in storage.</summary>
public sealed record ReliabilityOuterExecution(int? TaskNumber, int? Attempt, long ExecutionId);

/// <summary>ExactlyNumberedTasks contains the same task instances as Legacy.Tasks, restricted to rows
/// with valid persisted task numbers. Legacy may retain rows with narrowed numbers for scorecard parity.</summary>
public sealed record ReliabilityRunEvidence(RunMetricsData Legacy, IReadOnlyList<ReliabilityTaskReviewVerdict> FirstAttemptVerdicts,
    IReadOnlyList<ReliabilityOuterExecution> OuterExecutions, IReadOnlyList<ReliabilityFeedbackRow> FeedbackRows,
    IReadOnlyList<PlanTask> ExactlyNumberedTasks, IReadOnlyList<ReliabilitySatisfactionReview> SatisfactionReviews)
{
    public IReadOnlyList<ReliabilityOrdinaryReview> OrdinaryReviews { get; init; } = [];
    public IReadOnlyList<ReliabilityRunReview> RunReviews { get; init; } = [];
    /// <summary>Separate report-only panel inputs; null means that evidence capability is unavailable.</summary>
    public IReadOnlyList<ReliabilityPanelReview>? PanelReviews { get; init; }
    public IReadOnlyList<ReliabilityPanelAssignment>? PanelAssignments { get; init; }
    public IReadOnlyList<long> UnattributedOrdinaryReviewIds { get; init; } = [];
    public IReadOnlySet<long> ExecutionsWithInvalidTaskNumbers { get; init; } = new HashSet<long>();
}

public sealed record ReliabilityStartedTask(long RunId, int Number, TaskState State, int? FixRound,
    int ObservedAttempts, bool IncompleteAttemptIdentity, bool? FirstAttemptApproved);

public sealed record ReliabilityTaskObservations(IReadOnlyList<ReliabilityStartedTask> StartedTasks,
    IReadOnlyList<ReliabilityOuterExecution> UnattributableExecutions)
{
    public int UnattributableExecutionRows => UnattributableExecutions.Count;

    public static ReliabilityTaskObservations Project(ReliabilityRunEvidence evidence)
    {
        var data = evidence.Legacy;
        var tasks = evidence.ExactlyNumberedTasks.ToDictionary(t => t.Number);
        var verdicts = evidence.FirstAttemptVerdicts.ToLookup(v => v.TaskNumber);
        var started = new List<ReliabilityStartedTask>();
        var unattributable = new List<ReliabilityOuterExecution>();
        foreach (var group in evidence.OuterExecutions.GroupBy(e => e.TaskNumber))
        {
            if (group.Key is not int number || number <= 0 || !tasks.TryGetValue(number, out var task))
            {
                unattributable.AddRange(group);
                continue;
            }

            var attempts = group.Select(e => e.Attempt).Distinct().ToList();
            var decisions = verdicts[number].Select(v => v.Approved).Distinct().ToList();
            started.Add(new(data.Run.Id, number, task.State, task.FixRound,
                attempts.Count(a => a.HasValue), attempts.Contains(null),
                decisions.Count == 1 ? decisions[0] : null));
        }
        return new(started, unattributable);
    }
}

public sealed record ReliabilityTaskRates(int Started, int ObservedAttempts, int IncompleteAttempts,
    int Approved, int KnownVerdicts)
{
    public double? AttemptsPerStartedTask => Started == 0 || IncompleteAttempts > 0 ? null : (double)ObservedAttempts / Started;
    public double? FirstAttemptReviewAcceptance => KnownVerdicts == 0 ? null : (double)Approved / KnownVerdicts;
    public int UnknownVerdicts => Started - KnownVerdicts;

    public static ReliabilityTaskRates Count(IEnumerable<ReliabilityStartedTask> tasks)
    {
        int started = 0, attempts = 0, incomplete = 0, approved = 0, known = 0;
        foreach (var task in tasks)
        {
            started++;
            attempts += task.ObservedAttempts;
            if (task.IncompleteAttemptIdentity) incomplete++;
            if (task.FirstAttemptApproved.HasValue) known++;
            if (task.FirstAttemptApproved == true) approved++;
        }
        return new(started, attempts, incomplete, approved, known);
    }
}

public sealed record ReliabilityTaskMetrics(ReliabilityTaskRates AllStartedTasks, ReliabilityTaskRates FinalReviewFixTasks,
    int UnattributableExecutionRows)
{
    public static ReliabilityTaskMetrics Count(IEnumerable<ReliabilityTaskObservations> runs)
    {
        var tasks = runs.SelectMany(r => r.StartedTasks);
        return new(ReliabilityTaskRates.Count(tasks), ReliabilityTaskRates.Count(tasks.Where(t => t.FixRound is not null)),
            runs.Sum(r => r.UnattributableExecutionRows));
    }
}
