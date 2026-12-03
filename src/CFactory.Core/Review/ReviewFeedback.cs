namespace CFactory.Core;

/// <summary>A rejected review as feedback for the next implement attempt: the blocking findings only.</summary>
public static class ReviewFeedback
{
    public const string Source = "review";
    public const string Reason = "review-rejected";

    // IDs identify findings within a persisted review, not inferred identities across different reviews.
    internal static IEnumerable<(string? Id, ReviewFinding Finding)> Checklist(long executionId, IReadOnlyList<ReviewFinding> findings)
    {
        var number = 0;
        foreach (var finding in findings)
            yield return (finding.Severity == RuleSeverity.Must ? FormattableString.Invariant($"R{executionId}-B{++number}") : null, finding);
    }

    public static AttemptFeedback Create(int attempt, ReviewVerdict verdict, IReadOnlyList<string> changedFiles, long executionId)
    {
        var blocking = verdict.Findings.Where(f => f.Severity == RuleSeverity.Must).ToList();
        var summary = blocking.Count == 1
            ? "Review found 1 blocking finding."
            : $"Review found {blocking.Count} blocking findings.";
        if (blocking.Any(f => f.Origin is not null))
            summary += " Repair blockers: " + string.Join(", ", blocking.GroupBy(f => f.Origin ?? "unknown").Select(g => $"{g.Count()} {g.Key}")) + ".";
        return AttemptFeedback.Create(attempt, Source, Reason, summary, Details(executionId, blocking), changedFiles)
            with { ReviewExecutionId = executionId };
    }

    /// <summary>
    /// One block per finding, separated by a blank line; a block holds at most <see cref="MaxText"/> characters of the
    /// problem and of the fix. Blocks are added whole, never split, while the details, with the closing line naming the
    /// findings left out, stay within <see cref="AttemptFeedback.MaxDetails"/>.
    /// </summary>
    private static string Details(long executionId, IReadOnlyList<ReviewFinding> blocking)
    {
        const string separator = "\n\n";
        var shown = new List<string>();
        var length = 0;
        foreach (var (id, finding) in Checklist(executionId, blocking))
        {
            var block = $"{id} {Block(finding)}";
            var withBlock = length + (shown.Count > 0 ? separator.Length : 0) + block.Length;
            var left = blocking.Count - shown.Count - 1;
            var closing = left > 0 ? separator.Length + Closing(left).Length : 0;
            if (withBlock + closing > AttemptFeedback.MaxDetails) break;
            shown.Add(block);
            length = withBlock;
        }

        var hidden = blocking.Count - shown.Count;
        if (hidden > 0) shown.Add(Closing(hidden));
        return string.Join(separator, shown);
    }

    private static string Closing(int hidden) =>
        hidden == 1 ? "(1 more blocking finding not shown)" : $"({hidden} more blocking findings not shown)";

    /// <summary>The longest problem or fix a block holds, so that one finding cannot fill the details alone.</summary>
    private const int MaxText = 1_500;
    private const string Truncated = "… [truncated]";

    private static string Block(ReviewFinding finding)
    {
        var location = (finding.File ?? "no file") + (finding.Line is { } line ? $":{line}" : "");
        var criterion = finding.Criterion is { } id ? $"\nCriterion: {Cut(id)}" : "";
        var block = $"[{finding.Rule ?? "no rule"}] {location}{criterion}{(finding.Origin is null ? "" : $"\nOrigin: {finding.Origin}")}\nProblem: {Cut(finding.Problem)}";
        return string.IsNullOrWhiteSpace(finding.Fix) ? block : block + $"\nFix: {Cut(finding.Fix)}";
    }

    private static string Cut(string text) =>
        text.Length <= MaxText ? text : text[..(MaxText - Truncated.Length)] + Truncated;
}
