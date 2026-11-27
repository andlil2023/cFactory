namespace CFactory.Core;

public enum RunState { Queued, Running, Succeeded, Failed, Stopped, NeedsClarification, Paused, ReviewFailed, Blocked }

/// <summary>One unblock of a Blocked run: the developer's note (null when none) and when it was given. At is set by the store.</summary>
public sealed record RunUnblock(string? Note, DateTimeOffset At = default);

/// <summary>Limited: the agent was stopped by a usage limit.</summary>
public enum ExecutionState { Running, Succeeded, Failed, Stopped, Limited }

/// <summary>Source is "pbi:&lt;id&gt;" or "text".</summary>
public sealed record Run(long Id, string Source, string Title, PbiSnapshot Snapshot, RunState State,
    string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Repo = null, string? RepoPath = null, string? Branch = null, string? WorktreePath = null,
    string? CommitSha = null, IReadOnlyList<string>? ChangedFiles = null, long? ProceedsFrom = null,
    long? PullRequestId = null, string? PullRequestUrl = null,
    DateTimeOffset? ResumeAt = null);

public sealed record AgentExecution(long Id, long RunId, string Stage, string Role, string Model,
    ExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int InputTokens, int OutputTokens, string? Error, int Attempt = 1, int? Task = null);

/// <summary>Kind is "text", "tool", "system", "error" or "verify" (a line a verify command printed).</summary>
public sealed record OutputEvent(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);
