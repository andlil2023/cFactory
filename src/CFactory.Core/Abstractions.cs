namespace CFactory.Core;

public enum ToolProfile { None, WorktreeEdit }

public sealed record AgentRequest(string Role, string Model, string Prompt, string WorkingDirectory,
    ToolProfile Tools = ToolProfile.None);
public sealed record AgentOutput(string Kind, string Text);
public sealed record AgentResult(bool Success, string? Error, int InputTokens, int OutputTokens);

public interface IAgentRunner
{
    /// <summary>Throws OperationCanceledException when ct is cancelled (after killing the process).</summary>
    Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct);
}

public interface IStage
{
    string Name { get; }
    string Role { get; }
    string BuildPrompt(Run run);
}

public interface IRunStore
{
    Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot);
    Task<Run?> GetRunAsync(long id);
    /// <summary>Oldest first.</summary>
    Task<IReadOnlyList<Run>> ListRunsAsync();
    /// <summary>Sets StartedAt/FinishedAt as appropriate.</summary>
    Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null);
    Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model);
    Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error);
    /// <summary>Assigns the next Seq.</summary>
    Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text);
    Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId);
    Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId);
    /// <summary>Running to Failed; returns count.</summary>
    Task<int> FailInterruptedRunsAsync(string reason);
}

public interface IRunNotifier
{
    Task RunChangedAsync(Run run);
    Task ExecutionChangedAsync(AgentExecution execution);
    Task OutputAppendedAsync(long runId, OutputEvent output);
}
