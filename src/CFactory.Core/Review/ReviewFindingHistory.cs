namespace CFactory.Core;

/// <summary>Annotates findings with their relationship to earlier effective blockers. This does not affect decisions.</summary>
public static class ReviewFindingHistory
{
    public static IReadOnlyList<ReviewFinding> Annotate(IReadOnlyList<ReviewFinding> findings, IReadOnlyList<Review> earlier)
    {
        var blockers = earlier.SelectMany(r => r.Findings).Where(f => f.Severity == RuleSeverity.Must).ToArray();
        return [.. findings.Select(f => f with { History = blockers.Any(b => Matches(f, b)) ? "repeat" : "new" })];
    }

    internal static bool Matches(ReviewFinding current, ReviewFinding earlier)
    {
        if (string.IsNullOrWhiteSpace(current.File) || string.IsNullOrWhiteSpace(earlier.File) ||
            !string.Equals(current.File, earlier.File, StringComparison.Ordinal)) return false;
        var currentRule = !string.IsNullOrWhiteSpace(current.Rule);
        var earlierRule = !string.IsNullOrWhiteSpace(earlier.Rule);
        if (currentRule || earlierRule)
            return currentRule && earlierRule && string.Equals(current.Rule, earlier.Rule, StringComparison.OrdinalIgnoreCase);
        return !string.IsNullOrWhiteSpace(current.Criterion) && !string.IsNullOrWhiteSpace(earlier.Criterion) &&
            string.Equals(current.Criterion, earlier.Criterion, StringComparison.OrdinalIgnoreCase);
    }
}
