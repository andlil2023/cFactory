using System.Globalization;

namespace CFactory.Core.Metrics;

/// <summary>One selected repository run and its marker, read together before loading evidence.</summary>
public sealed record ReliabilityRun(Run Run, bool Reported)
{
    public DateOnly FinishDay => DateOnly.FromDateTime(Run.FinishedAt!.Value.UtcDateTime);
}

/// <summary>Optional reporting read capability; does not change the execution store contract.</summary>
public interface IReliabilityReader
{
    /// <summary>Returns each matching finished repository run once, without loading task or execution detail.</summary>
    Task<IReadOnlyList<ReliabilityRun>> SelectReliabilityRunsAsync(MetricsFilter filter);

    /// <summary>Loads scorecard inputs and persisted reliability evidence, without execution output.</summary>
    Task<ReliabilityRunEvidence> LoadReliabilityMetricsAsync(ReliabilityRun run);
}

public sealed record ReliabilityOutcomes(int Succeeded, int Failed, int Stopped, int NeedsClarification, int Reported)
{
    public int Runs => Succeeded + Failed + Stopped + NeedsClarification;
    public int SuccessDenominator => Succeeded + Failed;
    public double? SuccessRate => SuccessDenominator == 0 ? null : (double)Succeeded / SuccessDenominator;
}

public sealed record ReliabilityWeek(int IsoYear, int IsoWeek, ReliabilityOutcomes Outcomes, ReliabilityTaskMetrics TaskMetrics);

public sealed record ReliabilityWeekSeries(DateOnly? FirstMonday, DateOnly? LastMonday, IReadOnlyList<ReliabilityWeek> Populated);

public sealed record ReliabilityReport(ReliabilityOutcomes Total, ReliabilityWeekSeries WeekSeries, MetricsReport Legacy,
    ReliabilityTaskMetrics TaskMetrics, ReliabilityRejectionMetrics Rejections, ReliabilitySatisfactionMetrics AlreadySatisfied,
    ReliabilityRepairMetrics RepairProgress)
{
    public IReadOnlyList<ReliabilityFirstRepairCase> FirstRepairCases { get; init; } = [];
    public ReliabilityConvergenceSummary Convergence { get; init; } = ReliabilityConvergenceSummary.Empty;
    public IReadOnlyList<ReliabilityRecurrenceCase> RecurrenceCases { get; init; } = [];
    public IReadOnlyList<ReliabilityRepairComparisonCase> RepairComparisonCases { get; init; } = [];
    public ReliabilityPanelConsolidationSummary PanelConsolidation { get; init; } = ReliabilityPanelConsolidationSummary.Empty;
    public IReadOnlyList<ReliabilityPanelFindingCase> PanelFindingCases { get; init; } = [];
    public IReadOnlyList<ReliabilityPanelAssignmentIssue> PanelAssignmentIssues { get; init; } = [];

    public static async Task<ReliabilityReport> LoadAsync(IReliabilityReader reader, MetricsFilter filter)
    {
        if (filter.Since > filter.Until) throw new ArgumentException("Since must not be after until.", nameof(filter));
        var selected = await reader.SelectReliabilityRunsAsync(filter);
        var legacyData = new List<RunMetricsData>(selected.Count);
        var taskData = new Dictionary<long, ReliabilityTaskObservations>(selected.Count);
        var rejectionData = new List<ReliabilityRejectionObservations>(selected.Count);
        int established = 0, notEstablished = 0;
        ReliabilityRepairMetrics repairProgress = new(0, 0, 0, 0, 0, 0, 0, 0);
        var firstRepair = new List<ReliabilityFirstRepairCase>();
        var recurrence = new List<ReliabilityRecurrenceCase>();
        var comparisons = new List<ReliabilityRepairComparisonCase>();
        var panel = new List<ReliabilityPanelConsolidationProjection>();
        foreach (var run in selected)
        {
            var evidence = await reader.LoadReliabilityMetricsAsync(run);
            legacyData.Add(evidence.Legacy);
            taskData.Add(run.Run.Id, ReliabilityTaskObservations.Project(evidence));
            rejectionData.Add(ReliabilityRejectionObservations.Project(evidence));
            var establishedOnRun = ReliabilitySatisfactionMetrics.EstablishedTasks(evidence).Count;
            established += establishedOnRun;
            notEstablished += evidence.Legacy.Tasks.Count - establishedOnRun;
            repairProgress = repairProgress.Add(ReliabilityRepairMetrics.Count(ReliabilityTaskRepair.Project(evidence)));
            firstRepair.AddRange(ReliabilityFirstRepair.Project(evidence));
            var convergence = ReliabilityConvergence.Project(evidence);
            recurrence.AddRange(convergence.RecurrenceCases);
            comparisons.AddRange(convergence.RepairCases);
            panel.Add(ReliabilityPanelConsolidation.Project(evidence));
        }

        var unresolved = firstRepair.Count(c => c.Disposition == "unresolved");
        repairProgress = repairProgress with
        {
            FirstRepairEvaluableFindings = unresolved,
            FirstRepairUnresolvedFindings = unresolved,
            FirstRepairUnknownFindings = firstRepair.Count(c => c.FindingIndex.HasValue) - unresolved,
        };
        return new(Count(selected), WeeksFor(selected, filter, taskData), FactoryMetrics.ComputeSelected(legacyData),
            ReliabilityTaskMetrics.Count(taskData.Values), ReliabilityRejectionMetrics.Count(rejectionData),
            new(established, notEstablished), repairProgress)
        {
            FirstRepairCases = firstRepair,
            Convergence = ReliabilityConvergenceSummary.Count(recurrence, comparisons),
            RecurrenceCases = recurrence,
            RepairComparisonCases = comparisons,
            PanelConsolidation = ReliabilityPanelConsolidationSummary.Count(panel),
            PanelFindingCases = panel.SelectMany(p => p.Cases).ToArray(),
            PanelAssignmentIssues = panel.SelectMany(p => p.AssignmentIssues).ToArray(),
        };
    }

    private static ReliabilityWeekSeries WeeksFor(IReadOnlyList<ReliabilityRun> runs, MetricsFilter filter,
        IReadOnlyDictionary<long, ReliabilityTaskObservations> taskData)
    {
        if (runs.Count == 0 && (filter.Since is null || filter.Until is null)) return new(null, null, []);
        var first = filter.Since ?? runs.Min(r => r.FinishDay);
        var last = filter.Until ?? runs.Max(r => r.FinishDay);
        var populated = runs.GroupBy(r => Monday(r.FinishDay)).OrderBy(g => g.Key).Select(g =>
        {
            var monday = DateOnly.FromDayNumber(g.Key).ToDateTime(TimeOnly.MinValue);
            return new ReliabilityWeek(ISOWeek.GetYear(monday), ISOWeek.GetWeekOfYear(monday), Count(g),
                ReliabilityTaskMetrics.Count(g.Select(r => taskData[r.Run.Id])));
        }).ToList();
        return new(DateOnly.FromDayNumber(Monday(first)), DateOnly.FromDayNumber(Monday(last)), populated);
    }

    private static int Monday(DateOnly day) => day.DayNumber - ((int)day.DayOfWeek + 6) % 7;

    private static ReliabilityOutcomes Count(IEnumerable<ReliabilityRun> runs)
    {
        int succeeded = 0, failed = 0, stopped = 0, needsClarification = 0, reported = 0;
        foreach (var run in runs)
        {
            switch (run.Run.State)
            {
                case RunState.Succeeded: succeeded++; break;
                case RunState.Failed: failed++; break;
                case RunState.Stopped: stopped++; break;
                case RunState.NeedsClarification: needsClarification++; break;
            }
            if (run.Reported) reported++;
        }
        return new(succeeded, failed, stopped, needsClarification, reported);
    }
}
