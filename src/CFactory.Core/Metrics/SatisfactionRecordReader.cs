using System.Text.Json;

namespace CFactory.Core.Metrics;

/// <summary>Reads the persisted #77 v1 record; it does not inspect the referenced files or run commands.</summary>
internal static class SatisfactionRecordReader
{
    private const string Prefix = "cfactory:already-satisfied:v1:";

    public static bool TryReadReviewId(PlanTask task, out long reviewId)
    {
        reviewId = 0;
        if (task.State != TaskState.Done || task.CommitSha is not null || task.FixRound is not null ||
            task.Criteria is null || task.Explanation is not { } explanation ||
            !explanation.StartsWith(Prefix, StringComparison.Ordinal)) return false;

        try
        {
            using var document = JsonDocument.Parse(explanation.AsMemory(Prefix.Length));
            var record = document.RootElement;
            if (!IsUnambiguousObject(record) ||
                !record.TryGetProperty("reviewExecutionId", out var id) || id.ValueKind != JsonValueKind.Number ||
                !id.TryGetInt64(out var parsedId) || parsedId <= 0 || !HasText(record, "candidate") ||
                !CoversOwnedCriteria(record, "proposal", task.Criteria) ||
                !CoversOwnedCriteria(record, "independentEvidence", task.Criteria)) return false;

            reviewId = parsedId;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Invalid escaped text can fail when a parsed JSON string or property name is decoded.
            return false;
        }
    }

    private static bool CoversOwnedCriteria(JsonElement record, string property, IReadOnlyList<string> owned)
    {
        if (!record.TryGetProperty(property, out var array) || array.ValueKind != JsonValueKind.Array ||
            array.GetArrayLength() == 0) return false;

        var covered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            if (!IsUnambiguousObject(item) || !HasText(item, "criterion") || !HasText(item, "file") ||
                !HasText(item, "observation") || !HasText(item, "verification") ||
                !item.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
                !line.TryGetInt32(out var number) || number <= 0 ||
                !IsOptionalText(item, "verificationFile") || !IsOptionalText(item, "command") ||
                (item.TryGetProperty("verificationLine", out var verificationLine) &&
                    verificationLine.ValueKind != JsonValueKind.Null &&
                    (verificationLine.ValueKind != JsonValueKind.Number || !verificationLine.TryGetInt32(out _)))) return false;

            covered.Add(item.GetProperty("criterion").GetString()!);
        }
        return owned.All(covered.Contains);
    }

    private static bool IsUnambiguousObject(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(property => names.Add(property.Name));
    }

    private static bool HasText(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    private static bool IsOptionalText(JsonElement item, string name) =>
        !item.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null ||
        (value.ValueKind == JsonValueKind.String && value.GetString() is not null);
}

/// <summary>A successful #77 review from the selected run, with its checked persisted task identity.</summary>
public sealed record ReliabilitySatisfactionReview(long ExecutionId, int TaskNumber);

public sealed record ReliabilitySatisfactionMetrics(int Established, int NotEstablished)
{
    /// <summary>Task numbers on this run whose persisted v1 record and independent review agree.</summary>
    public static IReadOnlySet<int> EstablishedTasks(ReliabilityRunEvidence evidence)
    {
        var reviews = evidence.SatisfactionReviews.ToHashSet();
        return evidence.ExactlyNumberedTasks.Where(task =>
                SatisfactionRecordReader.TryReadReviewId(task, out var reviewId) && reviews.Contains(new(reviewId, task.Number)))
            .Select(task => task.Number).ToHashSet();
    }
}
