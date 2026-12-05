namespace CFactory.Core.Metrics;

public enum ScorecardOutcome { Open, Succeeded, Failed, Stopped, NeedsClarification }

/// <summary>Tokens and cost of one role. Cache and cost are null (unknown) when any execution of the role lacks them.</summary>
public sealed record RoleUsage(string Role, int? Input, int? CacheRead, int? CacheCreation, int? Output, decimal? Cost)
{
    /// <summary>Input already includes both cache kinds. Unknown when Input or Output is.</summary>
    public int? TotalTokens => Input is { } i && Output is { } o ? i + o : null;
}

public sealed record ReviewerFinal(string Reviewer, ReviewStatus? Status);

public sealed record SpecificationFigures(int Criteria, int BlockingGaps, int AssumptionNotes);

/// <summary>Every nullable value is unknown when null, never 0.</summary>
public sealed record RunScorecard(
    long RunId,
    ScorecardOutcome Outcome,
    int CommittedTasks,
    int PlannedTasks,
    int Replans,
    // Committed tasks whose implement attempt count is known.
    int AttemptKnownTasks,
    int FirstPassTasks,
    int AttemptsTotal,
    IReadOnlyDictionary<string, int> Rejections,
    int ReviewRounds,
    IReadOnlyList<ReviewerFinal> Reviewers,
    IReadOnlyDictionary<string, int> Interventions,
    // True for a run recorded before metrics: its interventions are only the derivable ones.
    bool InterventionsPartial,
    SpecificationFigures? Specification,
    int ChangedFiles,
    int? LinesAdded,
    int? LinesRemoved,
    IReadOnlyList<RoleUsage> UsageByRole,
    RoleUsage TotalUsage,
    TimeSpan? WallClock,
    TimeSpan? Paused,
    TimeSpan? Active,
    TimeSpan VerifyTime,
    PrOutcome? Pr = null)
{
    /// <summary>The pull request status (active, completed, abandoned); null (unknown) without an outcome.</summary>
    public string? PrStatus => Pr?.Status;

    /// <summary>From the run's finished_at to the pull request's closedDate, for a completed pull request.</summary>
    public TimeSpan? TimeToMerge => Pr is { Status: "completed", ClosedAt: { } closed } && FinishedAt is { } fin ? closed - fin : null;

    public bool? MergedAsIs => Pr?.MergedAsIs;
    public int? HumanCommits => Pr?.HumanCommits;
    public int? HumanLinesAdded => Pr?.HumanLinesAdded;
    public int? HumanLinesRemoved => Pr?.HumanLinesRemoved;

    /// <summary>The id of a possible revert pull request; never a certain one.</summary>
    public long? RevertPrId => Pr?.RevertPrId;

    /// <summary>The run's finished_at, kept for the time-to-merge figure.</summary>
    public DateTimeOffset? FinishedAt { get; init; }

    public static readonly string[] Roles = ["investigate", "implement", "review", "other"];

    public double? FirstPassYield => CommittedTasks == 0 || AttemptKnownTasks < CommittedTasks
        ? null : (double)FirstPassTasks / CommittedTasks;

    public double? AttemptsPerCommittedTask => CommittedTasks == 0 || AttemptKnownTasks < CommittedTasks
        ? null : (double)AttemptsTotal / CommittedTasks;

    public int InterventionCount => Interventions.Values.Sum();

    public decimal? Cost => TotalUsage.Cost;

    public static ScorecardOutcome OutcomeOf(RunState state) => state switch
    {
        RunState.Succeeded => ScorecardOutcome.Succeeded,
        RunState.Failed => ScorecardOutcome.Failed,
        RunState.Stopped => ScorecardOutcome.Stopped,
        RunState.NeedsClarification => ScorecardOutcome.NeedsClarification,
        _ => ScorecardOutcome.Open,
    };

    /// <summary>The cause of a rejected attempt: no-change, verify:&lt;name&gt;, review or other.</summary>
    public static string CauseOf(AttemptFeedback feedback)
    {
        if (feedback.Reason == "no-changes") return "no-change";
        if (feedback.Reason is "exit-code" or "timeout") return "verify:" + feedback.Source;
        if (feedback.Source == ReviewFeedback.Source) return "review";
        return "other";
    }

    internal static bool IsCommittedTask(PlanTask task) => task.State == TaskState.Done;

    // Legacy attempt identity uses the highest non-limited implement-role attempt,
    // not the distinct outer attempts used by the reliability report.
    internal static int? CommittedTaskAttempt(RunMetricsData data, PlanTask task)
    {
        var highest = data.Executions
            .Where(e => e.Role == "implement" && e.Task == task.Number && e.State != ExecutionState.Limited)
            .Select(e => e.Attempt).DefaultIfEmpty(0).Max();
        return highest > 0 ? highest : null;
    }

    public static RunScorecard Compute(RunMetricsData data)
    {
        var run = data.Run;
        var committed = data.Tasks.Where(IsCommittedTask).ToList();
        var planned = data.Tasks.Count(t => t.State != TaskState.Replaced);

        var attempts = new List<int>();
        foreach (var task in committed)
            if (CommittedTaskAttempt(data, task) is int attempt) attempts.Add(attempt);

        var rejections = data.Feedback.GroupBy(f => CauseOf(f.Feedback))
            .ToDictionary(g => g.Key, g => g.Count());

        var panel = data.Reviews.Where(r => r.Round != null && r.Reviewer != null).ToList();
        var rounds = panel.Count == 0 ? 0 : panel.Max(r => r.Round!.Value);
        var reviewers = panel.Where(r => r.Round == rounds).GroupBy(r => r.Reviewer!)
            .Select(g => new ReviewerFinal(g.Key, g.OrderByDescending(r => r.Id).First().Status)).ToList();

        var interventions = data.Interventions.GroupBy(i => i.Kind).ToDictionary(g => g.Key, g => g.Count());

        SpecificationFigures? spec = data.Specification is { } s
            ? new SpecificationFigures(s.Criteria.Count, s.Gaps.Count(g => g.Severity == GapSeverity.Blocking),
                s.Gaps.Count(g => g.Severity == GapSeverity.Note))
            : null;

        var lineTasks = committed;
        int? added = lineTasks.Any(t => t.LinesAdded is null) ? null : lineTasks.Sum(t => t.LinesAdded!.Value);
        int? removed = lineTasks.Any(t => t.LinesRemoved is null) ? null : lineTasks.Sum(t => t.LinesRemoved!.Value);

        var agent = data.Executions.Where(e => e.Role != "factory").ToList();
        var roleUsage = Roles.Select(role => UsageOf(role, agent.Where(e => RoleOf(e.Role) == role))).ToList();
        var total = UsageOf("total", agent);

        TimeSpan? wall = run.StartedAt is { } st && run.FinishedAt is { } fin ? fin - st : null;
        var paused = PausedTime(data);
        TimeSpan? active = wall is { } w && paused is { } p ? w - p : null;

        return new RunScorecard(run.Id, OutcomeOf(run.State), committed.Count, planned, data.Replans.Count,
            attempts.Count, attempts.Count(a => a == 1), attempts.Sum(), rejections, rounds, reviewers, interventions,
            !run.MetricsRecorded, spec, run.ChangedFiles?.Count ?? 0, added, removed, roleUsage, total, wall, paused, active,
            TimeSpan.FromTicks(data.VerifyResults.Sum(v => v.Duration.Ticks)), data.PrOutcome)
        {
            FinishedAt = run.FinishedAt,
        };
    }

    private static string RoleOf(string role) => role is "investigate" or "implement" or "review" ? role : "other";

    private static RoleUsage UsageOf(string role, IEnumerable<AgentExecution> executions)
    {
        var list = executions.ToList();
        // An agent execution without a result event is stored with 0 tokens and no cost: its tokens are unknown.
        var tokensKnown = list.All(e => e.CostUsd is not null);
        return new RoleUsage(role, tokensKnown ? list.Sum(e => e.InputTokens) : null,
            list.Any(e => e.CacheReadTokens is null) ? null : list.Sum(e => e.CacheReadTokens!.Value),
            list.Any(e => e.CacheCreationTokens is null) ? null : list.Sum(e => e.CacheCreationTokens!.Value),
            tokensKnown ? list.Sum(e => e.OutputTokens) : null,
            list.Any(e => e.CostUsd is null) ? null : list.Sum(e => e.CostUsd!.Value));
    }

    private static TimeSpan? PausedTime(RunMetricsData data)
    {
        if (data.Pauses.Count == 0 && !data.Run.MetricsRecorded)
            // Older run: only a usage limit pauses a run.
            return data.Executions.Any(e => e.State == ExecutionState.Limited) ? null : TimeSpan.Zero;

        var sum = TimeSpan.Zero;
        foreach (var pause in data.Pauses)
        {
            var end = pause.ResumedAt ?? data.Run.FinishedAt;
            if (end is null) return null;
            sum += end.Value - pause.PausedAt;
        }
        return sum;
    }
}
