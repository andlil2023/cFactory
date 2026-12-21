namespace CFactory.Core;

/// <summary>What the steps of one run share while the run executes.</summary>
public sealed class RunContext(Run run, string workingDirectory)
{
    /// <summary>Refreshed from the store by the scheduler after every step.</summary>
    public Run Run { get; set; } = run;

    /// <summary>&lt;workRoot&gt;\run-&lt;id&gt; until PrepareWorkspaceStep points it at the worktree.</summary>
    public string WorkingDirectory { get; set; } = workingDirectory;

    public Workspace? Workspace { get; set; }

    // Automatic replan continuation, scoped to this run and only the first replacement task.
    internal (int Task, string Prompt)? ReplanHandoff { get; set; }
    internal WorkspaceCheckpoint? RetainedCheckpoint { get; set; }
    internal int? RetainedReplan { get; set; }

    // Only compare to the exact review whose findings we are repairing. No stale baseline after restart/replan.
    internal (long Execution, string Tree)? LastReviewedTree { get; set; }

    // The worktree as the last checked implement attempt left it. In memory only: no stale baseline after a restart.
    internal (int? Task, int Attempt, string Tree)? LastAttemptTree { get; set; }

    // The status observed by NoChangesCheck before verification changes the worktree.
    internal IReadOnlyList<string>? PassChangedFiles { get; set; }
    internal IReadOnlyList<SatisfactionEvidence>? SatisfactionProposal { get; set; }
    internal SatisfactionRecord? VerifiedSatisfaction { get; set; }
    internal (int? Task, string History)? RejectedPassHistory { get; set; }

    /// <summary>Set by LoadRulesStep; empty for a run without a repository.</summary>
    public RuleSet Rules { get; set; } = RuleSet.Empty;

    /// <summary>The committed capture used by LoadRulesStep; null does not imply an empty capture.</summary>
    internal RuleSnapshot? CapturedPolicy { get; set; }

    /// <summary>The committed artifact policy for this repository run.</summary>
    public ArtifactPolicyCapture? CapturedArtifactPolicy { get; set; }

    /// <summary>Set by InvestigateStep, or loaded by the scheduler for a proceed run; null when the run was not investigated.</summary>
    public Specification? Specification { get; set; }

    /// <summary>The verify results of the attempt being checked; cleared before each attempt's checks.</summary>
    public List<VerifyResult> VerifyResults { get; } = [];

    public List<TaskTestVerificationEvidence> TaskTestEvidence { get; } = [];
    internal TaskProofReader ReadTaskProof { get; init; } = TaskExecutionProof.Missing;

    // Only the owning task gate sets this, after the current pass and applicable review. Never restored on reopen.
    internal (long Run, int Task, string Candidate)? ReadyTaskCandidate { get; set; }
    internal WorkspaceCheckpoint? HandoffToCommit { get; set; }

    /// <summary>The task being worked on; null outside the task loop.</summary>
    public int? TaskNumber { get; set; }

    /// <summary>The review round a fix task answers; null outside a fix task. Set by the task loop.</summary>
    public int? FixRound { get; set; }

    /// <summary>Null when the plan has one task and the run was never re-planned: the prompts are then unchanged.</summary>
    public TaskScope? Scope { get; set; }
}

/// <summary>A step other than the one running failed the run: StepRunner returns Message as the run's failure reason.</summary>
public sealed class StepFailedException(string step, string error, long? executionId = null, bool providerFailure = false, string failureKind = "tool or unknown failure")
    : Exception($"Step '{step}' failed: {error}")
{
    public long? ExecutionId { get; } = executionId;
    public bool ProviderFailure { get; } = providerFailure;
    public string FailureKind { get; } = failureKind;
    internal bool UntrustedTestResults { get; init; }
    internal string CheckName { get; } = step;
    internal string? ReportProblem { get; init; }
    internal ProofGap? RejectedProof { get; init; }
    internal TaskTestVerificationEvidence? FailedSelection { get; init; }
}

/// <summary>
/// How a step ended: Ok, Fail (the run fails with Error), or Clarify (the step succeeded, but the run ends as
/// NeedsClarification with Error as its reason).
/// </summary>
public sealed record StepResult(bool Success, string? Error, bool NeedsClarification = false, bool Verbatim = false)
{
    public static StepResult Ok { get; } = new(true, null);
    public static StepResult Fail(string error) => new(false, error);
    /// <summary>Fails the run with Error as its reason, without the "Step '...' failed: " prefix.</summary>
    public static StepResult FailWith(string reason) => new(false, reason, Verbatim: true);
    public static StepResult Clarify(string reason) => new(false, reason, true);
}

public interface IStep
{
    string Name { get; }
}

/// <summary>Code the factory runs itself.</summary>
public interface IFactoryStep : IStep
{
    /// <param name="write">Appends an output line: (kind, text).</param>
    Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct);
}

/// <summary>One finished attempt of an agent step: its number and every output line the runner produced, in order.</summary>
public sealed record AttemptInfo(int Number, IReadOnlyList<AgentOutput> Output, string? FinalText = null)
{
    internal PanelRepairRequestEvidence.ResolvedHandoff? Panel { get; init; }
    internal string? RecoveryReview { get; init; }
    internal HandoffRecovery? RecoveredHandoff { get; init; }
}

/// <summary>An agent a check ran as its own execution: that execution's id, the agent's final text and its output lines.</summary>
public sealed record CheckAgentRun(long ExecutionId, string? FinalText, IReadOnlyList<AgentOutput> Output);

/// <summary>What the runner offers a check while it judges an attempt.</summary>
public interface IAttemptServices
{
    /// <summary>Appends an output line to the judged attempt's execution.</summary>
    Task WriteAsync(string kind, string text);

    /// <summary>
    /// Runs an agent as its own execution: stage = stepName, model from config for role, the judged attempt's number.
    /// Writes the header line "&lt;stepName&gt;, attempt &lt;n&gt; of &lt;max&gt;", then each of notes as a system line.
    /// An agent failure finishes that execution Failed and throws StepFailedException(stepName, error).
    /// </summary>
    Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
        IReadOnlyList<string> notes, CancellationToken ct);
}

public interface IAttemptCheck
{
    /// <summary>
    /// True when a rejection by this check ends the step instead of leading to another attempt: asking the agent
    /// again would only push it towards a change it had no reason to make.
    /// </summary>
    bool Final => false;

    /// <summary>Null when the attempt is accepted.</summary>
    Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services, CancellationToken ct);
}

/// <summary>An agent run, retried while a check rejects the attempt.</summary>
public interface IAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }
    IReadOnlyList<IAttemptCheck> Checks { get; }
    string BuildPrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts);

    /// <summary>System lines written after the header of each attempt's execution.</summary>
    IReadOnlyList<string> Notes(RunContext context);

    /// <summary>Command lines the agent may run (ToolProfile.WorktreeEditVerify only).</summary>
    IReadOnlyList<string> AllowedCommands => [];

    /// <summary>The Bash timeout for the allowed commands.</summary>
    int? CommandTimeoutMinutes => null;
}

/// <summary>
/// One agent run whose final message the step judges while the execution is still running.
/// JudgeAsync returns null when the final message cannot be read: the agent is run once more, and a second
/// null fails the run with Unreadable.
/// </summary>
public interface IJudgedAgentStep : IStep
{
    string Role { get; }
    ToolProfile Tools { get; }

    /// <summary>The model of this step; null uses the model of its role.</summary>
    string? Model => null;

    /// <summary>The run's failure reason after two unreadable results, without the "Step '...' failed: " prefix.</summary>
    string Unreadable { get; }

    /// <summary>Specific execution error when the last answer was readable but invalid.</summary>
    string? ValidationError => null;

    string BuildPrompt(RunContext context);

    /// <summary>System lines written after the header of each run's execution; none by default.</summary>
    IReadOnlyList<string> Notes(RunContext context) => [];

    /// <param name="executionId">The execution that ran the agent.</param>
    /// <param name="write">Appends an output line to that execution: (kind, text).</param>
    Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
        Func<string, string, Task> write, CancellationToken ct);
}

/// <summary>A step that decides at run time whether it runs; a skipped step leaves no execution.</summary>
public interface ISkippableStep : IStep
{
    Task<bool> ShouldRunAsync(RunContext context, CancellationToken ct);
}

// Optional prompt-builder surfaces; existing step implementations keep their string-only contracts.
internal interface IPreparesAgentPrompt
{
    PreparedPrompt PreparePrompt(RunContext context, IReadOnlyList<AttemptFeedback> previousAttempts);
}

internal interface IPreparesJudgedPrompt
{
    PreparedPrompt PreparePrompt(RunContext context);
}

public interface IPipelineSelector
{
    IReadOnlyList<IStep> For(Run run);
}
