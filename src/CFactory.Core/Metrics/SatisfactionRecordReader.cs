using System.Text.Json;

namespace CFactory.Core.Metrics;

/// <summary>Reads the persisted #77 v1 record; it does not inspect the referenced files or run commands.</summary>
internal static class SatisfactionRecordReader
{
    private const string Prefix = "cfactory:already-satisfied:v1:";

    public static RecordedSatisfaction? ReadEstablished(PlanTask task, IReadOnlySet<ReliabilitySatisfactionReview> reviews) =>
        Read(task) is { } record && reviews.Contains(new(record.ReviewExecutionId, task.Number)) ? record : null;

    private static RecordedSatisfaction? Read(PlanTask task)
    {
        if (task.State != TaskState.Done || task.CommitSha is not null || task.FixRound is not null ||
            task.Criteria is null || task.Explanation is not { } explanation ||
            !explanation.StartsWith(Prefix, StringComparison.Ordinal)) return null;

        try
        {
            using var document = JsonDocument.Parse(explanation.AsMemory(Prefix.Length));
            var record = document.RootElement;
            if (!IsUnambiguousObject(record) ||
                !record.TryGetProperty("reviewExecutionId", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var parsedId) || parsedId <= 0 || ReadText(record, "candidate") is not { } candidate ||
                ReadEvidence(record, "proposal", task.Criteria) is not { } proposal ||
                ReadEvidence(record, "independentEvidence", task.Criteria) is not { } independent) return null;

            return new(parsedId, candidate, proposal, independent);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Invalid escaped text can fail when a parsed JSON string or property name is decoded.
            return null;
        }
    }

    private static IReadOnlyList<RecordedCriterionEvidence>? ReadEvidence(
        JsonElement record, string property, IReadOnlyList<string> owned)
    {
        if (!record.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() == 0) return null;

        var covered = new HashSet<string>(StringComparer.Ordinal);
        var evidence = new List<RecordedCriterionEvidence>();
        foreach (var item in array.EnumerateArray())
        {
            if (!IsUnambiguousObject(item) || ReadText(item, "criterion") is not { } criterion ||
                ReadText(item, "file") is not { } file || ReadText(item, "observation") is not { } observation ||
                ReadText(item, "verification") is not { } verification ||
                !item.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
                !line.TryGetInt32(out var number) || number <= 0 ||
                !TryReadOptionalText(item, "verificationFile", out var verificationFile) ||
                !TryReadOptionalText(item, "command", out var command)) return null;

            int? verificationLine = null;
            if (item.TryGetProperty("verificationLine", out var value) && value.ValueKind != JsonValueKind.Null)
            {
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var parsedLine)) return null;
                verificationLine = parsedLine;
            }
            covered.Add(criterion);
            evidence.Add(new(criterion, file, number, observation, verification, verificationFile, verificationLine, command));
        }
        return owned.All(covered.Contains) ? evidence : null;
    }

    private static bool IsUnambiguousObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static string? ReadText(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

    private static bool TryReadOptionalText(JsonElement item, string name, out string? text)
    {
        text = null;
        return !item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ||
            (value.ValueKind == JsonValueKind.String && (text = value.GetString()) is not null);
    }
}

public sealed record RecordedSatisfaction(long ReviewExecutionId, string Candidate,
    IReadOnlyList<RecordedCriterionEvidence> Proposal, IReadOnlyList<RecordedCriterionEvidence> IndependentEvidence);

public sealed record RecordedCriterionEvidence(string Criterion, string File, int Line, string Observation,
    string Verification, string? VerificationFile, int? VerificationLine, string? Command);

/// <summary>A successful #77 review from the selected run, with its checked persisted task identity.</summary>
public sealed record ReliabilitySatisfactionReview(long ExecutionId, int TaskNumber);

public sealed record ReliabilitySatisfactionMetrics(int Established, int NotEstablished)
{
    /// <summary>Task numbers on this run whose persisted v1 record and independent review agree.</summary>
    public static IReadOnlySet<int> EstablishedTasks(ReliabilityRunEvidence evidence)
    {
        var reviews = evidence.SatisfactionReviews.ToHashSet();
        return evidence.ExactlyNumberedTasks.Where(task => SatisfactionRecordReader.ReadEstablished(task, reviews) is not null)
            .Select(task => task.Number).ToHashSet();
    }
}
