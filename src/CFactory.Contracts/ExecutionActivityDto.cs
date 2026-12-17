namespace CFactory.Contracts;

/// <summary>Safe, transient observations for one active execution. No worker-provided free text is included.</summary>
public sealed record ExecutionActivityQuery(long RunId, long ExecutionId);
public sealed record ExecutionActivityDto(long RunId, long ExecutionId, string? Phase, DateTimeOffset? PhaseStartedAt,
    DateTimeOffset? LastProgressAt, DateTimeOffset? LastHeartbeatAt, IReadOnlyList<string>? ActiveTools, int? RetryAttempt,
    DateTimeOffset? ObservedAt = null, int? HeartbeatIntervalSeconds = null, int? ProviderSilenceWarningSeconds = null);
