using System.Text.Json;

namespace CFactory.Core;

public sealed record AttemptFeedback(int Attempt, string Source, string Reason, string Summary, string Details,
    IReadOnlyList<string> ChangedFiles)
{
    /// <summary>Execution of the ordinary task review that produced this rejection, when known.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? ReviewExecutionId { get; init; }

    /// <summary>Binding of a newly exhausted handoff to its source obligations and exact retained candidate.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? HandoffIdentity { get; init; }

    /// <summary>Validated IDs for a complete blocked handoff; absent on legacy feedback.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? BlockedIds { get; init; }

    /// <summary>Validated unfinished obligations, distinct from externally blocked items.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? UnfinishedIds { get; init; }

    /// <summary>Historical exploratory hint only. Never a source of verification or routing evidence.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExploratoryHint { get; init; }

    /// <summary>Factory snapshot of a blocked or unfinished candidate, when the workspace supports it.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BlockedCandidateTree { get; init; }

    /// <summary>Comparison with the preceding blocked candidate: changed, unchanged, or unavailable.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BlockedComparison { get; init; }

    /// <summary>Bounded untrusted diff from the preceding blocked candidate to this candidate.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BlockedRepairDelta { get; init; }

    /// <summary>Actual command outcomes from this rejected pass, not verification of the next edit. Absent on older rows.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<VerifyResult>? FactoryVerification { get; init; }

    /// <summary>Exact, unabridged failing test display names observed by this check, when available.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? FailedCases { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ReviewStall? Stall { get; init; }

    // A routing decision, never proof. Persisted with the rejection before any subsequent dispatch.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public VerificationRoute? Routing { get; init; }

    /// <summary>Bounded historical explanation, not input to proof, routing or escalation.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutionDiagnostic { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayDetails => ExecutionDiagnostic ?? (ExploratoryHint is null ? Details : ExploratoryHint + "\n" + Details);

    [System.Text.Json.Serialization.JsonIgnore]
    internal ProofGap? RejectedProof { get; init; }

    // Observations from a failed selection are for display only, never review evidence.
    [System.Text.Json.Serialization.JsonIgnore]
    internal TaskTestVerificationEvidence? FailedSelection { get; init; }

    public const int MaxDetails = 8000;

    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Null details become empty; details over <see cref="MaxDetails"/> keep their last characters.</summary>
    public static AttemptFeedback Create(int attempt, string source, string reason, string summary,
        string? details, IReadOnlyList<string> changedFiles)
    {
        var text = details ?? "";
        if (text.Length > MaxDetails) text = text[^MaxDetails..];
        return new AttemptFeedback(attempt, source, reason, summary, text, changedFiles);
    }

    // A diagnostic-bearing row has a bounded display contract on every prompt path,
    // including read-only corrections, checkpoint recovery and replanning.
    internal AttemptFeedback ForPrompt() => ExecutionDiagnostic is null ? this : this with
    {
        Summary = "See executionDiagnostic for this rejected pass.", Source = ExecutionDiagnostics.Label(Source),
        Details = "", FailedCases = null, Routing = null
    };

    public string ToJson() => JsonSerializer.Serialize(this, Compact);

    public static AttemptFeedback FromJson(string json) =>
        JsonSerializer.Deserialize<AttemptFeedback>(json, Compact)
        ?? throw new JsonException("Attempt feedback JSON was null.");

    public static string ToJsonArray(IEnumerable<AttemptFeedback> items) =>
        JsonSerializer.Serialize(items.ToArray(), Indented);
}
