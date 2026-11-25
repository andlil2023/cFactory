namespace CFactory.Core;

public sealed record ReviewFinding(RuleSeverity Severity, string? Rule, string? File, int? Line, string Problem, string? Fix,
    string? Criterion = null);

/// <summary>Rules: ids of the rules the reviewer was given. At is set by the store.</summary>
public sealed record Review(int Attempt, long ExecutionId, bool Approved, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFinding> Findings, DateTimeOffset At = default, int? Task = null);
