using System.Globalization;

namespace CFactory.Core;

public enum ReviewItemKind { Finding, Criterion, Error }

/// <summary>
/// A reference to one blocking item of a review: a finding "&lt;reviewId&gt;:&lt;index&gt;", an unmet criterion
/// "&lt;reviewId&gt;:criterion:&lt;criterionId&gt;" or an errored reviewer "&lt;reviewId&gt;:error".
/// </summary>
public sealed record ReviewItemRef(long ReviewId, ReviewItemKind Kind, int? Index, string? CriterionId)
{
    /// <summary>Null when the text is malformed.</summary>
    public static ReviewItemRef? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var bits = text.Trim().Split(':', 3);
        if (bits.Length < 2) return null;
        if (!long.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return null;

        if (bits.Length == 2)
        {
            if (bits[1] == "error") return new ReviewItemRef(id, ReviewItemKind.Error, null, null);
            return int.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                ? new ReviewItemRef(id, ReviewItemKind.Finding, index, null)
                : null;
        }

        return bits[1] == "criterion" && bits[2].Length > 0
            ? new ReviewItemRef(id, ReviewItemKind.Criterion, null, bits[2])
            : null;
    }

    /// <summary>The canonical form.</summary>
    public override string ToString() => Kind switch
    {
        ReviewItemKind.Finding => string.Create(CultureInfo.InvariantCulture, $"{ReviewId}:{Index}"),
        ReviewItemKind.Criterion => string.Create(CultureInfo.InvariantCulture, $"{ReviewId}:criterion:{CriterionId}"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{ReviewId}:error"),
    };
}
