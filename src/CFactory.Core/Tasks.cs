namespace CFactory.Core;

/// <summary>
/// Replaced: still Pending (or Blocked) when a re-plan replaced it. Stopped: Running when the run was stopped or the factory
/// restarted. Blocked: waits for an external dependency of the repository.
/// </summary>
public enum TaskState { Pending, Running, Done, Failed, Replaced, Stopped, Blocked }

public sealed record AssignedBlocker(string Id, ReviewFinding Finding)
{
    internal static AssignedBlocker[] FromReview(Review? review) => review is { Approved: false, Reviewer: null, Round: null }
        ? [.. ReviewFeedback.Checklist(review.ExecutionId, review.Findings).Where(i => i.Id is not null)
            .Select(i => new AssignedBlocker(i.Id!, i.Finding))]
        : [];
}

/// <summary>A task-local example of a criterion's observable behavior.</summary>
public sealed record TaskEvidence(string Criterion, string Condition, string Expected)
{
    // Additional fixture inputs, never a replacement for diff-based selection or proof of a pass.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FixtureFiles { get; init; }

    // Fully qualified test names the task check always runs, in addition to the diff-based selection.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? RequiredTests { get; init; }

    // Project-qualified execution requirements, optionally for an exact runtime row.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SelectedTest>? RequiredCases { get; init; }

    // A repair obligation created only by the factory; absent on planner tasks and manual retries.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FinalSuiteRepairObligation? FinalSuiteRepair { get; init; }

    // FinalRepairTask historically uses an empty criterion for final-suite diagnostic selection hints.
    // TaskPlan requires an assigned criterion, so an ordinary task cannot use this reserved shape.
    internal bool IsFinalCommandRepair => FinalSuiteRepair is not null || (Criterion == "" && RequiredTests?.Count > 0);
}

// Rebuilds can change a DLL's contents, but another output with the same filename cannot
// discharge its verification obligation. Store a portable worktree-relative path, not a temp root.
public sealed record RepairTestMethod(string AssemblyPath, string Method)
{
    internal static string RelativeDll(string worktree, string dll) =>
        Path.GetRelativePath(worktree, dll).Replace(Path.DirectorySeparatorChar, '/');
}
public sealed record FinalSuiteRepairObligation(string SourceCandidate, IReadOnlyList<RepairTestMethod> RequiredPassingMethods);

/// <summary>
/// A task as a plan proposes it, before the store gives it a number. BlockedOn: the name of the external dependency the
/// task waits for (it is stored as a Blocked task), BlockedReason why.
/// </summary>
/// <summary>Exact source references owned by a repair and selected as context for it.</summary>
public sealed record PanelRepairAssignment(IReadOnlyList<string> Findings, IReadOnlyList<string> CriterionContext);

public sealed record TaskDraft(string Title, string Description, IReadOnlyList<string> Criteria, IReadOnlyList<string> Areas,
    int? FixRound = null, string? BlockedOn = null, string? BlockedReason = null, TaskEvidence? Evidence = null,
    IReadOnlyList<AssignedBlocker>? AssignedBlockers = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public PanelRepairAssignment? PanelAssignment { get; init; }
}

/// <summary>Number: 1, 2, 3, ... per run, never reused. Plan: 1 for the investigator's plan, 2 for the first re-plan, and so on.</summary>
public sealed record PlanTask(int Number, int Plan, string Title, string Description, IReadOnlyList<string> Criteria,
    IReadOnlyList<string> Areas, TaskState State = TaskState.Pending, string? CommitSha = null,
    IReadOnlyList<string>? ChangedFiles = null, int? FixRound = null, string? Explanation = null,
    int? LinesAdded = null, int? LinesRemoved = null,
    string? BlockedOn = null, string? BlockedReason = null, TaskEvidence? Evidence = null,
    IReadOnlyList<AssignedBlocker>? AssignedBlockers = null)
{
    /// <summary>A factory-recorded no-change completion; legacy and fix-task explanations are not treated as one.</summary>
    public SatisfactionRecord? AlreadySatisfied => State == TaskState.Done && FixRound is null && CommitSha is null
        ? SatisfactionRecord.Decode(Explanation) : null;
}

/// <summary>Configured churn limits that governed this decision, independent of later configuration changes.</summary>
public sealed record ReplanLimits(int MaxNewTasksPerReplan, int MaxReplacedTasksPerRun);

/// <summary>Plan: the plan it produced, or would have produced. Met: ids of the criteria already met. At is set by the store.</summary>
public sealed record Replan(int Plan, int FailedTask, long ExecutionId, bool Solvable, string Reason,
    IReadOnlyList<string> Met, DateTimeOffset At = default, ReplanLimits? Limits = null);

/// <summary>
/// What the agents of one task are told. Plan is the current plan in order. Replan is the run's latest re-plan,
/// null when the run was never re-planned.
/// FailedTaskTitle is the title of the task whose failure caused the latest re-plan, null when the run was never re-planned.
/// </summary>
public sealed record TaskScope(PlanTask Task, int Position, int Size, IReadOnlyList<PlanTask> Plan, Replan? Replan,
    string? FailedTaskTitle = null, bool EvidenceOnly = false)
{
    internal bool EvidenceRecheck { get; init; }
    internal bool ObserveReviewResults { get; init; }
    internal bool CaptureTaskTestResults { get; init; }
    internal bool ObserveRepairResults => Task.FixRound is not null || EvidenceRecheck;
    internal bool RequireVerifiedResults => CaptureTaskTestResults || ObserveRepairResults || ObserveReviewResults;
}

/// <summary>Task: the task the feedback belongs to, or null.</summary>
public sealed record StoredFeedback(string Step, int? Task, AttemptFeedback Feedback)
{
    public long? Id { get; init; }
}
