namespace CFactory.Contracts;

/// <summary>Cases is empty or null for every case; K null gives the default.</summary>
public sealed record BenchStartRequest(IReadOnlyList<string>? Cases = null, int? K = null, string? Label = null);

public sealed record BenchStartedDto(long BenchId, int RunsQueued);

public sealed record BenchSummaryDto(long Id, string? Label, int K, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt,
    int ItemsDone, int ItemsTotal);

public sealed record BenchReviewerDto(string Name, string Model, string? PromptFile);

/// <summary>The configuration a benchmark started with.</summary>
public sealed record BenchConfigDto(IReadOnlyDictionary<string, string> Models, IReadOnlyList<BenchReviewerDto> Reviewers,
    int MaxAttempts, int MaxTasks, int MaxReplans, string RulesHash, string Version,
    string AgentBackend = "claude-code", string? Provider = null, int MaxVerifyRepairs = 0,
    int? MaxNewTasksPerReplan = null, int? MaxReplacedTasksPerRun = null);

/// <summary>Result is null until known; RunState is the state of the item's run.</summary>
public sealed record BenchItemDto(string Case, int Iteration, long RunId, string? RunState, string? Result);

/// <summary>PassAtK and PassPowK are null while the case is pending.</summary>
public sealed record BenchCaseDto(string Name, int Items, int Done, int Passed, int Errors, bool Pending,
    bool? PassAtK, bool? PassPowK, double? MeanFirstPassYield, decimal? MeanCost, double? MeanActiveSeconds);

public sealed record BenchTotalsDto(int Cases, int FinishedCases, int PendingCases, int PassAtKCases, int PassPowKCases,
    double? PassAtKShare, double? PassPowKShare, int ErrorItems, decimal TotalCost);

public sealed record BenchReportDto(long Id, string? Label, int K, DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt,
    BenchConfigDto Config, IReadOnlyList<BenchItemDto> Items, IReadOnlyList<BenchCaseDto> Cases, BenchTotalsDto Totals);

public sealed record BenchConfigDifferenceDto(string Field, string? Value, string? Other);

public sealed record BenchCaseChangeDto(string Name, int Passed, int OtherPassed, int Items, int OtherItems,
    bool? PassAtK, bool? OtherPassAtK, bool? PassPowK, bool? OtherPassPowK, decimal? CostChange, double? TimeChangeSeconds);

public sealed record BenchTotalChangeDto(int Cases, double? PassAtKShare, double? OtherPassAtKShare,
    double? PassPowKShare, double? OtherPassPowKShare, decimal Cost, decimal OtherCost, double TimeSeconds, double OtherTimeSeconds);

public sealed record BenchCompareDto(BenchReportDto Report, BenchReportDto Other,
    IReadOnlyList<BenchConfigDifferenceDto> Differences, IReadOnlyList<BenchCaseChangeDto> Cases,
    IReadOnlyList<string> OnlyInReport, IReadOnlyList<string> OnlyInOther, BenchTotalChangeDto Total);

public sealed record BenchStopDto(int Stopped);
