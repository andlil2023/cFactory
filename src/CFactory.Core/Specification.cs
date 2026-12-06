namespace CFactory.Core;

public enum CriterionCheck { Test, Review, Manual }

public enum GapSeverity { Blocking, Note }

public enum SpecificationOutcome { Clear, NeedsClarification, Proceeded }

/// <summary>Investigator claims about verification; existing evidence is not a test result.</summary>
public sealed record VerificationPlan(string Risk, string ExistingEvidence, string Gaps, string Level, string Ownership)
{
    public static VerificationPlan Unknown { get; } = new("unknown", "unknown", "unknown", "unknown", "unknown");
}

public sealed record Criterion(string Id, string Text, string? Source, CriterionCheck Check, string? How,
    VerificationPlan? Verification = null);

/// <summary>Criterion: a criterion id or null. Accepted: a blocking gap the developer accepted with cfactory proceed.</summary>
public sealed record Gap(GapSeverity Severity, string? Criterion, string Problem, string? Assumption, bool Accepted = false);

public sealed record ExpectedArea(string Path, string? Why);

/// <summary>At is set by the store.</summary>
public sealed record Specification(long ExecutionId, SpecificationOutcome Outcome, string Summary,
    IReadOnlyList<Criterion> Criteria, IReadOnlyList<Gap> Gaps, IReadOnlyList<ExpectedArea> Areas, DateTimeOffset At = default);
