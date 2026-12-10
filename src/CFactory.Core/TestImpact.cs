
namespace CFactory.Core;

/// <summary>Actual TRX rows from one completed verification invocation, not inferred AC coverage.</summary>
public sealed record TaskTestVerificationEvidence(string Command, string Scope, IReadOnlyList<string> Classes,
    IReadOnlyList<SelectedTestActual> Results, int OmittedResults = 0)
{
    internal static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public string? FallbackReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? ReviewFixtures { get; init; }
    public int OmittedPotentiallyRelevantResults { get; init; }
    public bool EvidenceLimited { get; init; }

    // Keep full rows in durable output. Review receives selected/changed fixtures and non-passes,
    // with an explicit omission count, instead of thousands of unrelated full-suite results.
    public TaskTestVerificationEvidence ForReview(IReadOnlyList<string> changed, int budget = TaskTestEvidenceFormatter.MaxCharacters) =>
        TaskTestEvidenceFormatter.Project(this, changed, budget);
}
