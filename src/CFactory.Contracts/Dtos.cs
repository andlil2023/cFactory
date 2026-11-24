namespace CFactory.Contracts;

/// <summary>Model and token counts come from the run's executions: last model, summed tokens.</summary>
public sealed record RunDto(long Id, string Source, string Title, string State, string? FailureReason,
    string SnapshotSha256, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Model, int InputTokens, int OutputTokens);

public sealed record ExecutionDto(long Id, long RunId, string Stage, string Role, string Model, string State,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int InputTokens, int OutputTokens, string? Error);

public sealed record OutputEventDto(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);

public sealed record RunDetailDto(RunDto Run, string SnapshotText, IReadOnlyList<ExecutionDto> Executions,
    IReadOnlyList<OutputEventDto> Output);

public sealed record SubmitRequest(string Source, string Title, string SnapshotText);

public sealed record FactoryStateDto(string MachineName, IReadOnlyList<RunDto> Runs);
