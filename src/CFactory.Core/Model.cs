namespace CFactory.Core;

public enum RunState { Queued, Running, Succeeded, Failed, Stopped, NeedsClarification, Paused, ReviewFailed, Blocked }

/// <summary>One unblock of a Blocked run: the developer's note (null when none) and when it was given. At is set by the store.</summary>
public sealed record RunUnblock(string? Note, DateTimeOffset At = default);

/// <summary>
/// The last read outcome of a run's pull request. Status: active, completed or abandoned. Null MergedAsIs and human figures
/// mean unknown. RevertPrId is a possible revert, never a certain one. Final outcomes are not read again.
/// </summary>
public sealed record PrOutcome(long RunId, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, bool? MergedAsIs,
    int? HumanCommits, int? HumanLinesAdded, int? HumanLinesRemoved, long? RevertPrId, bool Final, DateTimeOffset SyncedAt);

/// <summary>Limited: the agent was stopped by a usage limit.</summary>
public enum ExecutionState { Running, Succeeded, Failed, Stopped, Limited }

/// <summary>A person acting on a run. Kind: proceed, retry, fix, accept, stop or resume.</summary>
public sealed record Intervention(long Id, long RunId, string Kind, DateTimeOffset At, string? Note);

public sealed record RunPause(long RunId, DateTimeOffset PausedAt, DateTimeOffset? ResumedAt, string Reason);

/// <summary>Source is pbi:&lt;id&gt;, a GitHub issue URL, text, or a benchmark case reference.</summary>
public sealed record Run(long Id, string Source, string Title, PbiSnapshot Snapshot, RunState State,
    string? FailureReason, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Repo = null, string? RepoPath = null, string? Branch = null, string? WorktreePath = null,
    string? CommitSha = null, IReadOnlyList<string>? ChangedFiles = null, long? ProceedsFrom = null,
    long? PullRequestId = null, string? PullRequestUrl = null,
    DateTimeOffset? ResumeAt = null, bool MetricsRecorded = true,
    string? BaseCommit = null, long? BenchId = null, string AgentBackend = AgentBackends.ClaudeCode,
    string HostingProvider = GitHosting.AzureDevOps, string? GitHubRepository = null, bool IsHeld = false,
    bool FinalVerificationEnrolled = false);

public sealed record AgentExecution(long Id, long RunId, string Stage, string Role, string Model,
    ExecutionState State, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt,
    int InputTokens, int OutputTokens, string? Error, int Attempt = 1, int? Task = null,
    int? CacheCreationTokens = null, int? CacheReadTokens = null, decimal? CostUsd = null, int? Turns = null,
    long? ApiDurationMs = null, string? AgentBackend = null, string? Provider = null);

/// <summary>Kind is "text", "tool", "system", "error" or "verify" (a line a verify command printed).</summary>
public sealed record OutputEvent(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);
