namespace CFactory.Contracts;

/// <summary>Model and token counts come from the run's executions: last non-empty model, summed tokens.</summary>
public sealed record RunDto(long Id, string Source, string Title, string State, string? FailureReason,
    string SnapshotSha256, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
    string? Model, int InputTokens, int OutputTokens,
    string? Repo = null, string? Branch = null, string? CommitSha = null);

public sealed record ExecutionDto(long Id, long RunId, string Stage, string Role, string Model, string State,
    DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, int InputTokens, int OutputTokens, string? Error, int Attempt = 1);

public sealed record OutputEventDto(long ExecutionId, int Seq, DateTimeOffset At, string Kind, string Text);

public sealed record AttemptFeedbackDto(string Step, int Attempt, string Source, string Reason, string Summary,
    string Details, IReadOnlyList<string> ChangedFiles);

public sealed record ReviewFindingDto(string Severity, string? Rule, string? File, int? Line, string Problem, string? Fix); // "must" | "should"

public sealed record ReviewDto(int Attempt, long ExecutionId, string Outcome, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFindingDto> Findings, DateTimeOffset At); // "approved" | "rejected"

public sealed record RunDetailDto(RunDto Run, string SnapshotText, IReadOnlyList<ExecutionDto> Executions,
    IReadOnlyList<OutputEventDto> Output, string? WorktreePath = null,
    IReadOnlyList<string>? ChangedFiles = null, IReadOnlyList<AttemptFeedbackDto>? Feedback = null,
    IReadOnlyList<ReviewDto>? Reviews = null);

public sealed record SubmitRequest(string Source, string Title, string SnapshotText, string? Repo = null);

public sealed record FactoryStateDto(string MachineName, IReadOnlyList<RunDto> Runs);
