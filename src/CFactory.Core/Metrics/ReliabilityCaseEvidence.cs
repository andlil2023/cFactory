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
    private ILookup<int, ReliabilityOrdinaryReview>? _reviewsByTask;
    private readonly Dictionary<int, (int? Task, ReliabilityRepairFinding? Finding, bool Unavailable)> _taskFindings = [];
    private (int? Task, ReliabilityRepairFinding? Finding, bool Unavailable)? _runFinding;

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

    public (int? Task, ReliabilityRepairFinding? Finding, bool Unavailable) LatestBlockingFinding(int? number)
    {
        if (number is int task)
        {
            if (!_taskFindings.TryGetValue(task, out var finding))
                _taskFindings[task] = finding = FindLatestBlockingFinding(task);
            return finding;
        }
        if (_runFinding is { } cached) return cached;
        var latest = FindLatestBlockingFinding(null);
        _runFinding = latest;
        return latest;
    }

    private (int? Task, ReliabilityRepairFinding? Finding, bool Unavailable) FindLatestBlockingFinding(int? number)
    {
        var ordinary = number is int taskNumber
            ? (_reviewsByTask ??= Evidence.OrdinaryReviews.ToLookup(r => r.TaskNumber))[taskNumber]
            : Evidence.OrdinaryReviews;
        var reviews = ordinary.Where(r => Repairs.ContainsKey(r.TaskNumber))
            .Select(r => (Task: (int?)r.TaskNumber, r.Id, r.At, r.Findings));
        if (number is null)
            reviews = reviews.Concat(Evidence.RunReviews.Select(r => (Task: (int?)null, r.Id, r.At, r.Findings)));

        // Unreadable findings may hide a blocker. An older unreadable review cannot displace a
        // newer known blocker, but otherwise we cannot distinguish the latest from missing evidence.
        var candidates = reviews.Where(r => r.Findings is null || r.Findings.Any(f => f.Severity == RuleSeverity.Must))
            .OrderByDescending(r => r.At is null).ThenByDescending(r => r.At).ThenByDescending(r => r.Id).ToList();
        if (candidates.Count == 0) return (number, null, false);
        var latest = candidates[0];
        if (latest.At is null || latest.Findings is null) return (number, null, true);
        if (latest.Task is int task)
            return (task, Repairs[task].LatestRecordedBlockingFinding, false);

        var findings = latest.Findings!;
        var index = Enumerable.Range(0, findings.Count).First(i => findings[i].Severity == RuleSeverity.Must);
        return (null, new(latest.Id, index, findings[index], HistoricalRepeat: null), false);
    }
}
