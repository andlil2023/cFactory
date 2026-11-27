namespace CFactory.Contracts;

/// <summary>The stored outcome of the pull request of a run. RevertPrId is only a possible revert.</summary>
public sealed record PrOutcomeDto(long RunId, string Status, DateTimeOffset CreatedAt, DateTimeOffset? ClosedAt, bool? MergedAsIs,
    int? HumanCommits, int? HumanLinesAdded, int? HumanLinesRemoved, long? RevertPrId, bool Final, DateTimeOffset SyncedAt);

/// <summary>A run whose pull request could not be read; nothing was stored for it.</summary>
public sealed record PrSyncFailureDto(long RunId, string Command, string Message);

public sealed record PrSyncResultDto(IReadOnlyList<PrOutcomeDto> Synced, IReadOnlyList<PrSyncFailureDto> Failures);
