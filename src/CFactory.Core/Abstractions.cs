namespace CFactory.Core;

/// <summary>Internal worker edit provenance; never a model-supplied tool parameter.</summary>
public sealed record QuickCheckEdit(string Path, string? Original, string Current);
public delegate Task<string> TrackedQuickCheck(string name, string? filter, IReadOnlyList<QuickCheckEdit>? changes, CancellationToken ct);

public enum ToolProfile { None, WorktreeEdit, WorktreeRead, WorktreeEditVerify }

/// <summary>AllowedCommands: command lines the agent may run (WorktreeEditVerify only). CommandTimeoutMinutes: the Bash timeout for them.</summary>
public sealed record AgentRequest(string Role, string Model, string Prompt, string WorkingDirectory,
    ToolProfile Tools = ToolProfile.None, IReadOnlyList<string>? AllowedCommands = null, int? CommandTimeoutMinutes = null)
{
    public IReadOnlyList<string> QuickCheckNames { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, string?, CancellationToken, Task<string>>? RunQuickCheck { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public TrackedQuickCheck? RunTrackedQuickCheck { get; init; }
    /// <summary>Read-only lookup bound to this review's evidence scope; never a test runner.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<string, int, CancellationToken, Task<string>>? ReadTestResults { get; init; }
    /// <summary>Host-owned transient activity destination; never serialized to the worker.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public PiExecutionActivity? PiActivity { get; init; }
    public IReadOnlyList<string> AllowedCommands { get; init; } = AllowedCommands ?? [];
}
public enum WorkspaceToolOutcome { LookupMiss, EditDenied }
public sealed record AgentOutput(string Kind, string Text)
{
    // Optional worker metadata on error events; never inferred from agent-authored text.
    public WorkspaceToolOutcome? ToolOutcome { get; init; }
}
public enum AgentFailureOrigin { Provider, Worker, Unknown }
/// <summary>FinalText: the agent’s authoritative final answer when it succeeded, else null.</summary>
public sealed record AgentResult(bool Success, string? Error, int InputTokens, int OutputTokens, string? FinalText = null,
    bool UsageLimited = false, DateTimeOffset? LimitResetsAt = null, ExecutionUsage? Usage = null)
{
    public AgentFailureOrigin? FailureOrigin { get; init; }
}

/// <summary>The usage of a result event beyond the token sums; null means unknown, never 0.</summary>
public sealed record ExecutionUsage(int? CacheCreationTokens, int? CacheReadTokens, decimal? CostUsd, int? Turns, long? ApiDurationMs);

public interface IAgentRunner
{
    /// <summary>Throws OperationCanceledException when ct is cancelled (after killing the process).</summary>
    Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct);
}

public interface IRunStore
{
    Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null,
        long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode,
        string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null);
    Task<Run?> GetRunAsync(long id);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Run>> ListRunsAsync();
    /// <summary>Sets StartedAt/FinishedAt as appropriate.</summary>
    Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null);
    /// <summary>Sets the hold on a queued run; returns null if the run is missing or not queued.</summary>
    Task<Run?> SetRunHeldAsync(long id, bool isHeld);
    /// <summary>Running to Paused with the resume time; SetRunStateAsync to any other state clears it.</summary>
    Task<Run> PauseRunAsync(long id, DateTimeOffset resumeAt);
    /// <summary>The pauses of a run, oldest first. An open pause has no ResumedAt.</summary>
    Task<IReadOnlyList<RunPause>> ListPausesAsync(long runId);
    Task AddInterventionAsync(long runId, string kind, string? note = null);
    /// <summary>The interventions of a run, oldest first.</summary>
    Task<IReadOnlyList<Intervention>> ListInterventionsAsync(long runId);
    Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1, int? task = null);
    Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error,
        ExecutionUsage? usage = null);
    /// <summary>Assigns the next Seq.</summary>
    Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text);
    Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId);
    Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId);
    /// <summary>Records the workspace association. A null baseCommit leaves the stored base unchanged.</summary>
    Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath, string? baseCommit = null);
    Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles);
    /// <summary>WorktreePath becomes null; branch, commit and changed files are kept.</summary>
    Task<Run> ClearRunWorktreeAsync(long id);
    /// <summary>Stores the pull request of the run; a second call for a run that already has one throws InvalidOperationException.</summary>
    Task<Run> SetRunPullRequestAsync(long id, long pullRequestId, string pullRequestUrl);
    Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null);
    /// <summary>Oldest first; all steps when step is null; all tasks when task is null.</summary>
    Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null, int? task = null);
    /// <summary>Oldest first, every step and task, with the task each belongs to.</summary>
    Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId);
    /// <summary>Returns the id of the stored review.</summary>
    Task<long> AddReviewAsync(long runId, Review review);
    Task AddReviewDecisionAsync(long runId, ReviewDecision decision);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId);
    /// <summary>Idempotently confirms that a legacy panel round completed without reviewer work.</summary>
    Task RecordEmptyLegacyReviewRoundAsync(long runId, int round);
    /// <summary>Legacy carry-forward evidence, distinguishing actual completions from display-only upgrade rows.</summary>
    Task<IReadOnlyList<LegacyReviewRoundEvidence>> ListLegacyReviewRoundEvidenceAsync(long runId);
    Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Review>> ListReviewsAsync(long runId);
    /// <summary>Replaces all verify results of the run with the given ones.</summary>
    Task ReplaceVerifyResultsAsync(long runId, IReadOnlyList<VerifyResult> results);
    /// <summary>In the order they ran.</summary>
    Task<IReadOnlyList<VerifyResult>> ListVerifyResultsAsync(long runId);
    /// <summary>Written once per run: a second call for the same run throws InvalidOperationException.</summary>
    Task AddSpecificationAsync(long runId, Specification specification);
    Task<Specification?> GetSpecificationAsync(long runId);
    /// <summary>Stores the drafts as Pending tasks of the given plan with the next free numbers; returns them.</summary>
    Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts);
    /// <summary>In one transaction: every Pending task of the run becomes Replaced, then the drafts are added as AddTasksAsync does.</summary>
    Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts);

    /// <summary>
    /// In one transaction: marks the given tasks and every Pending task Replaced, then adds the drafts as Pending tasks.
    /// </summary>
    Task<IReadOnlyList<PlanTask>> ReplaceTasksAsync(long runId, int plan, IReadOnlyList<int> replaceNumbers,
        IReadOnlyList<TaskDraft> drafts);
    /// <summary>
    /// In one transaction: every Blocked task of the run becomes Pending (a note that is not blank is appended to their
    /// descriptions as "\n\nDeveloper's note on unblock: note"), the unblock is stored with the note (null when blank) and the
    /// run goes Blocked -> Queued. Nothing changes when any part fails. Returns the queued run.
    /// </summary>
    Task<Run> UnblockTasksAsync(long runId, string? note);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<RunUnblock>> ListUnblocksAsync(long runId);
    /// <summary>Number order.</summary>
    Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId);
    Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state);
    Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles,
        int? linesAdded = null, int? linesRemoved = null);
    Task AddReplanAsync(long runId, Replan replan);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Replan>> ListReplansAsync(long runId);
    /// <summary>Paused runs and their tasks are left alone. Running to Failed, and the Running tasks of those runs to Stopped; returns count.</summary>
    Task<int> FailInterruptedRunsAsync(string reason);
    Task<PrOutcome?> GetPrOutcomeAsync(long runId);
    /// <summary>Inserts the outcome of the run or replaces the one it has.</summary>
    Task UpsertPrOutcomeAsync(PrOutcome outcome);
    /// <summary>Ordered by run id.</summary>
    Task<IReadOnlyList<PrOutcome>> ListPrOutcomesAsync();
}

/// <summary>Atomically records evidence and completes a task without creating a commit.</summary>
public interface IAlreadySatisfiedStore
{
    Task<PlanTask> CompleteAlreadySatisfiedAsync(long runId, int task, SatisfactionRecord evidence);
}

public interface IRunNotifier
{
    Task RunChangedAsync(Run run);
    Task ExecutionChangedAsync(AgentExecution execution);
    Task OutputAppendedAsync(long runId, OutputEvent output);
}
