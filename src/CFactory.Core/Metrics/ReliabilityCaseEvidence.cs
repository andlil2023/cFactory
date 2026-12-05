using System.Globalization;

namespace CFactory.Core.Metrics;

/// <summary>Case summaries use the same selected runs and projections as the reliability totals.</summary>
public sealed class ReliabilityCaseEvidence(ReliabilityRunEvidence evidence)
{
    public ReliabilityRunEvidence Evidence { get; } = evidence;
    public ReliabilityTaskObservations Attempts => _attempts ??= ReliabilityTaskObservations.Project(Evidence);
    public ReliabilityRejectionObservations Rejections => _rejections ??= ReliabilityRejectionObservations.Project(Evidence);
    public IReadOnlySet<int> EstablishedTasks => _established ??= ReliabilitySatisfactionMetrics.EstablishedTasks(Evidence);
    public IReadOnlyDictionary<int, ReliabilityTaskRepair> Repairs => _repairs ??= ReliabilityTaskRepair.Project(Evidence)
        .ToDictionary(t => t.TaskNumber);

    // BasedOn and LeftOut are run counts. Evaluating a singleton with the original formulas
    // identifies its membership even if the resulting figure itself has no value (e.g. cost on a failed run).
    public MetricsFigures LegacyMembership => _legacy ??= FactoryMetrics.Figures([RunScorecard.Compute(Evidence.Legacy)]);

    private ReliabilityTaskObservations? _attempts;
    private ReliabilityRejectionObservations? _rejections;
    private IReadOnlySet<int>? _established;
    private IReadOnlyDictionary<int, ReliabilityTaskRepair>? _repairs;
    private MetricsFigures? _legacy;
    private (int Task, ReliabilityRepairFinding Finding)? _runFinding;
    private bool _runFindingComputed;

    public IEnumerable<(int? TaskNumber, int Attempts)> LegacyCommittedTaskValues()
    {
        var tasks = Evidence.Legacy.Tasks.Where(RunScorecard.IsCommittedTask)
            .Select(t => (Task: t, Attempts: RunScorecard.CommittedTaskAttempt(Evidence.Legacy, t))).ToList();
        // FactoryMetrics excludes the entire run if any committed task has an unknown attempt count.
        if (tasks.Any(t => t.Attempts is null)) yield break;

        // The exact list is a subset of the same rows. Don't match on a narrowed number:
        // a malformed row can narrow to the same number as a legitimate task.
        var exact = new HashSet<PlanTask>(Evidence.ExactlyNumberedTasks, ReferenceEqualityComparer.Instance);
        foreach (var (task, attempts) in tasks)
            yield return (exact.Contains(task) ? task.Number : null, attempts!.Value);
    }

    public static bool MatchesWeek(ReliabilityRun run, int year, int week)
    {
        var date = run.FinishDay.ToDateTime(TimeOnly.MinValue);
        return ISOWeek.GetYear(date) == year && ISOWeek.GetWeekOfYear(date) == week;
    }

    public (int Task, ReliabilityRepairFinding Finding)? LatestBlockingFinding(int? number)
    {
        if (number is int task)
            return Repairs.GetValueOrDefault(task)?.LatestRecordedBlockingFinding is { } finding ? (task, finding) : null;
        if (_runFindingComputed) return _runFinding;
        _runFindingComputed = true;
        var reviews = Evidence.OrdinaryReviews.Where(r => Repairs.ContainsKey(r.TaskNumber)).ToList();
        if (reviews.Any(r => r.At is null && (r.Findings is null || r.Findings.Any(f => f.Severity == RuleSeverity.Must))))
            return null;
        var latest = reviews.Where(r => r.Findings?.Any(f => f.Severity == RuleSeverity.Must) == true)
            .OrderByDescending(r => r.At).ThenByDescending(r => r.Id).FirstOrDefault();
        if (latest is not null && Repairs[latest.TaskNumber].LatestRecordedBlockingFinding is { } blocker)
            _runFinding = (latest.TaskNumber, blocker);
        return _runFinding;
    }
}
