using System.Text.Json;

namespace CFactory.Core;

// Claims are untrusted: validity here establishes only that the handoff is complete,
// not that the change or reference proves anything. The caller must still verify and review.
internal sealed record TaskReviewDisposition(string Id, string Status, string? Change, string? Reference, string? Justification, string? Impediment);
internal sealed record TaskReviewDispositionResult(IReadOnlyList<TaskReviewDisposition> Dispositions, IReadOnlyList<string> Corrections)
{
    internal bool Complete => Corrections.Count == 0;
    internal bool Reviewable => Complete && Dispositions.All(d => d.Status is "addressed" or "disputed");
}

internal static class TaskReviewDispositions
{
    internal const int MaxFieldLength = 1_500;

    // JSON can encode each UTF-16 code unit as six characters (\uXXXX). The
    // allowance covers all four descriptive fields, escaped IDs, syntax and whitespace.
    // Input is measured in UTF-16 code units, before parsing; excess is rejected, never clipped.
    internal static long MaxEncodedLength(IReadOnlyList<string> expectedIds) =>
        256L + expectedIds.Sum(id => 256L + 6L * id.Length + 4L * 6 * MaxFieldLength);

    internal static TaskReviewDispositionResult Parse(string? finalText, IReadOnlyList<string> expectedIds, bool allowUnfinished = false)
    {
        var errors = new List<string>();
        var claims = new List<TaskReviewDisposition>();
        var expected = new HashSet<string>(expectedIds, StringComparer.Ordinal);
        if (expected.Count != expectedIds.Count)
            throw new ArgumentException("Expected IDs must be unique.", nameof(expectedIds));
        TaskReviewDispositionResult Result() => new(claims, errors);
        void Missing(IEnumerable<string> seen)
        {
            var present = new HashSet<string>(seen, StringComparer.Ordinal);
            foreach (var id in expectedIds.Where(id => !present.Contains(id)))
                errors.Add($"{id}: provide exactly one disposition.");
        }
        if (finalText is null || finalText.Length > MaxEncodedLength(expectedIds))
        {
            errors.Add("Final disposition JSON is missing or exceeds the encoded input limit.");
            Missing([]);
            return Result();
        }
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(finalText);
        }
        catch (ArgumentException)
        {
            errors.Add("Final response must be a single valid JSON disposition object with valid strings.");
            Missing([]);
            return Result();
        }
        catch (JsonException ex)
        {
            // The exception message can quote private model output. Only expose the
            // parser position; never search for an embedded JSON object to accept.
            errors.Add($"Invalid disposition JSON (line {ex.LineNumber + 1}, byte {ex.BytePositionInLine + 1}). " +
                "Return one JSON object with no preface, code fence or trailing text.");
            Missing([]);
            return Result();
        }
        using (document)
        try
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !HasOnly(root, "dispositions") ||
                !root.TryGetProperty("dispositions", out var array) || array.ValueKind != JsonValueKind.Array)
            {
                errors.Add("Provide one JSON object containing a dispositions array.");
                Missing([]);
                return Result();
            }
            if (array.GetArrayLength() > expectedIds.Count)
            {
                errors.Add("Too many dispositions; provide exactly one per current ID, without duplicates or foreign IDs.");
                Missing([]);
                return Result();
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in array.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object ||
                    entry.EnumerateObject().Count(p => p.Name == "id") != 1 ||
                    !StringValue(entry, "id", out var id) || string.IsNullOrWhiteSpace(id))
                {
                    errors.Add("Malformed disposition: provide an object with a current ID and valid fields.");
                    continue;
                }
                if (!expected.Contains(id)) { errors.Add("A foreign or stale ID was supplied; use only current IDs."); continue; }
                if (!seen.Add(id)) { errors.Add($"{id}: duplicate disposition; provide exactly one."); continue; }
                var allowed = new HashSet<string>(["id", "status", "change", "reference", "justification", "impediment"], StringComparer.Ordinal);
                var fieldNames = new HashSet<string>(StringComparer.Ordinal);
                var invalidShape = false;
                foreach (var property in entry.EnumerateObject())
                {
                    if (!allowed.Contains(property.Name))
                    {
                        errors.Add($"{id}: unexpected field; use only id, status, change, reference, justification or impediment.");
                        invalidShape = true;
                        break;
                    }
                    else if (!fieldNames.Add(property.Name))
                    {
                        errors.Add($"{id}: duplicate field '{property.Name}'; provide it only once.");
                        invalidShape = true;
                        break;
                    }
                }
                if (invalidShape) continue;
                var valid = true;
                string? Field(string name, bool required)
                {
                    if (!entry.TryGetProperty(name, out var value))
                    {
                        if (required) { errors.Add($"{id}: provide {name}."); valid = false; }
                        return null;
                    }
                    if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text ||
                        text.Length > MaxFieldLength || string.IsNullOrWhiteSpace(text))
                    {
                        errors.Add($"{id}: {name} must be nonblank text of at most {MaxFieldLength} UTF-16 code units.");
                        valid = false;
                        return null;
                    }
                    return text;
                }
                var status = Field("status", true);
                if (status is not ("addressed" or "disputed" or "blocked") && !(allowUnfinished && status == "unfinished"))
                {
                    errors.Add(allowUnfinished ? $"{id}: status must be addressed, disputed, unfinished or blocked."
                        : $"{id}: status must be addressed, disputed or blocked."); valid = false;
                }
                var change = Field("change", status == "addressed");
                var reference = Field("reference", status == "addressed");
                var justification = Field("justification", status is "disputed" or "unfinished");
                var impediment = Field("impediment", status == "blocked");
                if (valid) claims.Add(new(id, status!, change, reference, justification, impediment));
            }
            Missing(seen);
            return Result();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            claims.Clear();
            errors.Add("Final response must be a single valid JSON disposition object with valid strings.");
            Missing([]);
            return Result();
        }
    }

    private static bool StringValue(JsonElement obj, string name, out string? value)
    {
        value = null;
        if (!obj.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString();
        return true;
    }

    private static bool HasOnly(JsonElement obj, params string[] names)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in obj.EnumerateObject())
            if (!names.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name)) return false;
        return true;
    }
}
