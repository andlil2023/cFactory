namespace CFactory.Core;

public enum RunState { Queued, Running, Succeeded, Failed, Stopped }

public enum ExecutionState { Running, Succeeded, Failed, Stopped }

/// <summary>Source is "pbi:&lt;id&gt;" or "text".</summary>
public sealed record Run(long Id, string Source, string Title, PbiSnapshot Snapshot, RunState State,
    string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

public sealed record AgentExecution(long Id, long RunId, string Stage, string Role, string Model,
    ExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int InputTokens, int OutputTokens, string? Error);

/// <summary>Kind is "text", "tool", "system" or "error".</summary>
public sealed record OutputEvent(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);
