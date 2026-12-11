using System.Text.Json;

namespace CFactory.Core;

/// <summary>Untrusted, criterion-scoped evidence for a proposed or independently reviewed no-change task.</summary>
public sealed record SatisfactionEvidence(string Criterion, string File, int Line, string Observation, string Verification,
    string? VerificationFile = null, int? VerificationLine = null, string? Command = null);

public sealed record SatisfactionRecord(long ReviewExecutionId, string Candidate, IReadOnlyList<SatisfactionEvidence> Proposal,
    IReadOnlyList<SatisfactionEvidence> IndependentEvidence)
{
    private const string Prefix = "cfactory:already-satisfied:v1:";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static string Encode(SatisfactionRecord record) => Prefix + JsonSerializer.Serialize(record, Json);
    public static SatisfactionRecord? Decode(string? text)
    {
        if (text is null || !text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try
        {
            var record = JsonSerializer.Deserialize<SatisfactionRecord>(text[Prefix.Length..], Json);
            return record is { ReviewExecutionId: > 0, Proposal.Count: > 0, IndependentEvidence.Count: > 0 } &&
                !string.IsNullOrWhiteSpace(record.Candidate) ? record : null;
        }
        catch (JsonException) { return null; }
    }
}

internal static class AlreadySatisfiedClaim
{
    internal static bool HasVerifiableCriteria(IReadOnlyCollection<string> ids, Specification specification) =>
        ids.Count > 0 && ids.All(id => specification.Criteria.Any(c =>
            c.Check != CriterionCheck.Manual && c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));

    // Bounded input; accepting a claim never establishes that the cited behavior actually holds.
    public static IReadOnlyList<SatisfactionEvidence>? Parse(string? text, IReadOnlyCollection<string> criteria, bool review)
    {
        if (text is null || text.Length > 32000 || criteria.Count == 0) return null;
        using var document = FinalJson.LastObject(text);
        if (document is null) return null;
        var root = document.RootElement;
        var flag = review ? "independentlyVerified" : "alreadySatisfied";
        if (!root.TryGetProperty(flag, out var accepted) || accepted.ValueKind != JsonValueKind.True ||
            !root.TryGetProperty("evidence", out var entries) || entries.ValueKind != JsonValueKind.Array) return null;
        var result = new List<SatisfactionEvidence>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in entries.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || result.Count >= 100) return null;
            var id = Text(item, "criterion");
            var file = Text(item, "file");
            var observation = Text(item, "observation");
            var verification = Text(item, "verification");
            if (id is null || file is null || observation is null || verification is null ||
                !criteria.Contains(id, StringComparer.OrdinalIgnoreCase) || !seen.Add(id) ||
                !item.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
                !line.TryGetInt32(out var number) || number is < 1 or > 100000)
                return null;
            var testFile = Text(item, "verificationFile");
            var command = Text(item, "command");
            int? testLine = null;
            if (item.TryGetProperty("verificationLine", out var testLineValue) && testLineValue.ValueKind != JsonValueKind.Null)
            {
                if (testLineValue.ValueKind != JsonValueKind.Number || !testLineValue.TryGetInt32(out var parsed) || parsed is < 1 or > 100000)
                    return null;
                testLine = parsed;
            }
            result.Add(new SatisfactionEvidence(id, file, number, observation, verification, testFile, testLine, command));
        }
        return seen.Count == criteria.Count ? result : null;
    }

    private static string? Text(JsonElement item, string key)
    {
        if (!item.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) return null;
        var text = value.GetString()?.Trim();
        return string.IsNullOrEmpty(text) || text.Length > 2000 ? null : text;
    }

    /// <summary>Test criteria need an actual test-file line and a matching passed factory command.</summary>
    public static bool VerificationExists(string root, IReadOnlyList<SatisfactionEvidence> evidence,
        Specification specification, IReadOnlyList<VerifyResult> results)
    {
        foreach (var item in evidence)
        {
            var criterion = specification.Criteria.FirstOrDefault(c => c.Id.Equals(item.Criterion, StringComparison.OrdinalIgnoreCase));
            if (criterion is null || criterion.Check == CriterionCheck.Manual) return false;
            if (criterion.Check != CriterionCheck.Test) continue;
            if (item.VerificationFile is null || item.VerificationLine is null || item.Command is null ||
                !results.Any(r => r.Passed && r.Name.Equals(item.Command, StringComparison.OrdinalIgnoreCase)) ||
                !SourcesExist(root, [item with { File = item.VerificationFile, Line = item.VerificationLine.Value }])) return false;
        }
        return true;
    }

    /// <summary>Require real, non-linked files and existing cited lines inside the verified workspace.</summary>
    public static bool SourcesExist(string root, IReadOnlyList<SatisfactionEvidence> evidence)
    {
        try
        {
            var basePath = Path.GetFullPath(root);
            foreach (var item in evidence)
            {
                if (Path.IsPathRooted(item.File)) return false;
                var parts = item.File.Replace('\\', '/').Split('/');
                if (parts.Any(p => p is "" or "." or ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase))) return false;
                var path = basePath;
                foreach (var part in parts)
                {
                    path = Path.Combine(path, part);
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                }
                if (!File.Exists(path) || !File.ReadLines(path).Take(item.Line).Skip(item.Line - 1).Any()) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }
}
