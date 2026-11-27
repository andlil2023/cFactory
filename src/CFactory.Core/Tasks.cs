namespace CFactory.Core;

/// <summary>Replaced: still Pending when a re-plan replaced it. Stopped: Running when the run was stopped or the factory restarted.</summary>
public enum TaskState { Pending, Running, Done, Failed, Replaced, Stopped }

/// <summary>A task as a plan proposes it, before the store gives it a number.</summary>
public sealed record TaskDraft(string Title, string Description, IReadOnlyList<string> Criteria, IReadOnlyList<string> Areas,
    int? FixRound = null);

/// <summary>Number: 1, 2, 3, ... per run, never reused. Plan: 1 for the investigator's plan, 2 for the first re-plan, and so on.</summary>
public sealed record PlanTask(int Number, int Plan, string Title, string Description, IReadOnlyList<string> Criteria,
    IReadOnlyList<string> Areas, TaskState State = TaskState.Pending, string? CommitSha = null,
    IReadOnlyList<string>? ChangedFiles = null, int? FixRound = null, string? Explanation = null,
    int? LinesAdded = null, int? LinesRemoved = null);

/// <summary>Plan: the plan it produced, or would have produced. Met: ids of the criteria already met. At is set by the store.</summary>
public sealed record Replan(int Plan, int FailedTask, long ExecutionId, bool Solvable, string Reason,
    IReadOnlyList<string> Met, DateTimeOffset At = default);

/// <summary>
/// What the agents of one task are told. Plan is the current plan in order. Replan is the run's latest re-plan,
/// null when the run was never re-planned.
/// FailedTaskTitle is the title of the task whose failure caused the latest re-plan, null when the run was never re-planned.
/// </summary>
public sealed record TaskScope(PlanTask Task, int Position, int Size, IReadOnlyList<PlanTask> Plan, Replan? Replan,
    string? FailedTaskTitle = null);

/// <summary>Task: the task the feedback belongs to, or null.</summary>
public sealed record StoredFeedback(string Step, int? Task, AttemptFeedback Feedback);
