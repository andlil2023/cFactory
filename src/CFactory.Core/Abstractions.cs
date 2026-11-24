namespace CFactory.Core;

public enum ToolProfile { None, WorktreeEdit, WorktreeRead }

public sealed record AgentRequest(string Role, string Model, string Prompt, string WorkingDirectory,
    ToolProfile Tools = ToolProfile.None);
public sealed record AgentOutput(string Kind, string Text);
/// <summary>FinalText: the result line's "result" string when the run succeeded, else null.</summary>
public sealed record AgentResult(bool Success, string? Error, int InputTokens, int OutputTokens, string? FinalText = null);

public interface IAgentRunner
{
    /// <summary>Throws OperationCanceledException when ct is cancelled (after killing the process).</summary>
    Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct);
}

public interface IRunStore
{
    Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null,
        long? proceedsFrom = null);
    Task<Run?> GetRunAsync(long id);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Run>> ListRunsAsync();
    /// <summary>Sets StartedAt/FinishedAt as appropriate.</summary>
    Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null);
    Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1);
    Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error);
    /// <summary>Assigns the next Seq.</summary>
    Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text);
    Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId);
    Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId);
    Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath);
    Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles);
    /// <summary>WorktreePath becomes null; branch, commit and changed files are kept.</summary>
    Task<Run> ClearRunWorktreeAsync(long id);
    Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback);
    /// <summary>Oldest first; all steps when step is null.</summary>
    Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null);
    Task AddReviewAsync(long runId, Review review);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Review>> ListReviewsAsync(long runId);
    /// <summary>Written once per run: a second call for the same run throws InvalidOperationException.</summary>
    Task AddSpecificationAsync(long runId, Specification specification);
    Task<Specification?> GetSpecificationAsync(long runId);
    /// <summary>Running to Failed; returns count.</summary>
    Task<int> FailInterruptedRunsAsync(string reason);
}

public interface IRunNotifier
{
    Task RunChangedAsync(Run run);
    Task ExecutionChangedAsync(AgentExecution execution);
    Task OutputAppendedAsync(long runId, OutputEvent output);
}
