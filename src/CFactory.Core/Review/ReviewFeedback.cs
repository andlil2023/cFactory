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

    /// <summary>
    /// Recognizes a leading formatted citation in legacy display text, not an authoritative checklist.
    /// Finding fields can themselves contain newlines and formatter markers, so this only establishes
    /// that the first displayed block could have been emitted by <see cref="Details"/>.
    /// </summary>
    internal static long? LeadingExecutionId(string? details)
    {
        if (string.IsNullOrEmpty(details) || details.Length > AttemptFeedback.MaxDetails || details[0] != 'R') return null;
        var endId = details.IndexOf("-B1 [", StringComparison.Ordinal);
        if (endId <= 1 || !long.TryParse(details.AsSpan(1, endId - 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var executionId) ||
            executionId.ToString(System.Globalization.CultureInfo.InvariantCulture) != details[1..endId]) return null;

        // Fields are unescaped and may contain formatter markers. Consider possible whole-block
        // boundaries, but only accept a following header if the rest is itself formatted blocks.
        var footer = details.LastIndexOf("\n\n(", StringComparison.Ordinal);
        bool HasBlocks(int contentEnd)
        {
        var memo = new Dictionary<(int Start, int Ordinal), bool>();
        bool Blocks(int start, int ordinal)
        {
            if (memo.TryGetValue((start, ordinal), out var cached)) return cached;
            var prefix = FormattableString.Invariant($"R{executionId}-B{ordinal} [");
            if (!details.AsSpan(start, contentEnd - start).StartsWith(prefix, StringComparison.Ordinal))
                return memo[(start, ordinal)] = false;
            var header = start + prefix.Length;
            var close = details.IndexOf("] ", header, StringComparison.Ordinal);
            if (close < 0 || close >= contentEnd) return memo[(start, ordinal)] = false;

            var boundary = contentEnd;
            var nextPrefix = FormattableString.Invariant($"\n\nR{executionId}-B{ordinal + 1} [");
            while (true)
            {
                if ((boundary == contentEnd || Blocks(boundary + 2, ordinal + 1)) && ValidBlock(header, close, boundary))
                    return memo[(start, ordinal)] = true;
                if (boundary == contentEnd)
                    boundary = details.IndexOf(nextPrefix, header, StringComparison.Ordinal);
                else
                    boundary = details.IndexOf(nextPrefix, boundary + 2, StringComparison.Ordinal);
                if (boundary < 0 || boundary >= contentEnd) break;
            }
            return memo[(start, ordinal)] = false;
        }
        return Blocks(0, 1);
        }

        bool ValidBlock(int header, int close, int end)
        {
            var problem = details.IndexOf("\nProblem: ", header, StringComparison.Ordinal);
            while (problem >= 0 && problem < end)
            {
                if (close < problem)
                {
                    var value = problem + "\nProblem: ".Length;
                    if (value <= end && end - value <= MaxText) return true;
                    var fix = details.IndexOf("\nFix: ", value, StringComparison.Ordinal);
                    while (fix >= 0 && fix < end)
                    {
                        var fixValue = fix + "\nFix: ".Length;
                        if (fix - value <= MaxText && fixValue <= end && end - fixValue <= MaxText &&
                            !string.IsNullOrWhiteSpace(details[fixValue..end])) return true;
                        fix = details.IndexOf("\nFix: ", fixValue, StringComparison.Ordinal);
                    }
                }
                problem = details.IndexOf("\nProblem: ", problem + 1, StringComparison.Ordinal);
            }
            return false;
        }

        // A footer-shaped suffix may also be literal finding text (notably a Fix).
        // Accept either complete interpretation; never discard the suffix unconditionally.
        return HasBlocks(details.Length) ||
            (footer >= 0 && IsClosing(details[(footer + 2)..]) && HasBlocks(footer))
            ? executionId : null;
    }

    private static bool IsClosing(string text)
    {
        if (!text.StartsWith('(') || !text.EndsWith(')')) return false;
        var space = text.IndexOf(' ');
        if (space <= 1 || !int.TryParse(text.AsSpan(1, space - 1), out var count) || count <= 0) return false;
        return text == Closing(count);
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
