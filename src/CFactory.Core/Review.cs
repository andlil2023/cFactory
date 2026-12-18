namespace CFactory.Core;

public sealed record ReviewFinding(RuleSeverity Severity, string? Rule, string? File, int? Line, string Problem, string? Fix,
    string? Criterion = null, string? Origin = null)
{
    /// <summary>Factory-owned history annotation, when this is a later review.</summary>
    public string? History { get; init; }
    public OrdinaryCriterionEvidence? CriterionEvidence { get; init; }
    public string? CriterionDemotionReason { get; init; }
    public string? Grounding { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewRecheck? Recheck { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewPlanConflict? PlanConflict { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool MissingExecutionEvidence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RepairTest { get; init; }
}

/// <summary>Independent review evidence, never a ground for making a finding blocking.
/// A null owner explicitly reports a missing prerequisite rather than a later owner.</summary>
public sealed record ReviewPlanConflict(int Task, int? Owner, string Prerequisite, string WhyBefore);

public sealed record ReviewRecheck(string PriorBlockerId, string Trigger, string Failure);

public sealed record OrdinaryCriterionInspection(string Result, IReadOnlyList<string>? InspectedTests, string? Searched, string Missing);
public sealed record OrdinaryCriterionEvidence(string Kind, string Trigger, string Failure, OrdinaryCriterionInspection? Inspection = null);

/// <summary>
/// Rules: ids of the rules the reviewer was given. At is set by the store. Criteria: the per-criterion results of a
/// final review; empty for a task review.
/// </summary>
public sealed record Review(int Attempt, long ExecutionId, bool Approved, string Summary,
    IReadOnlyList<string> Rules, IReadOnlyList<ReviewFinding> Findings, DateTimeOffset At = default, int? Task = null,
    IReadOnlyList<CriterionResult>? Criteria = null)
{
    public IReadOnlyList<CriterionResult> Criteria { get; init; } = Criteria ?? [];
    /// <summary>Set by the store.</summary>
    public long Id { get; init; }
    /// <summary>The panel reviewer; null for a task review and for older reviews.</summary>
    public string? Reviewer { get; init; }
    public int? Round { get; init; }
    public string? Model { get; init; }
    public ReviewStatus? Status { get; init; }

    public static bool IsLegacyFinalAcceptance(bool hasTask, bool hasReviewer, bool hasCriteria) =>
        !hasTask && !hasReviewer && hasCriteria;
}

/// <summary>Optional presentation read that can retain verdicts with unreadable timestamps, findings or verdict status.</summary>
public interface IRunDetailReviewReader
{
    Task<IReadOnlyList<RunDetailReview>> ListRunDetailReviewsAsync(long runId);
}

public sealed record RunDetailReview(Review Review, DateTimeOffset? RecordedAt, bool FindingsUnavailable = false, bool StatusUnavailable = false)
{
    // Panel actions read every persisted review strictly, not just the visible panel round.
    public bool HasUnreadableEvidence => FindingsUnavailable || StatusUnavailable || RecordedAt is null;
}

public enum ReviewStatus { Pass, Fail, Error }

public enum ReviewAction { SendBack, Accept }

/// <summary>Carry-forward evidence; Completed is true only when the panel confirmed an execution-free completion.</summary>
public sealed record LegacyReviewRoundEvidence(int Round, bool Completed);

public sealed record ReviewDecision(int Round, ReviewAction Action, IReadOnlyList<string> Selected,
    IReadOnlyList<string> Dismissed, string? Note, DateTimeOffset At = default)
{
    /// <summary>Display policy captured at send-back; does not determine how the next panel runs. Null when not recorded.</summary>
    public bool? CarryDismissalsIntoPendingRound { get; init; }
}
