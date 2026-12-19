using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Recognize explicit start conditions, not every reference in a GitHub issue. Never parse proof from prose.</summary>
internal sealed record DeliveryGate(int Number, bool Tracker, bool PullRequest)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Sentences = new(@"[.!?;]\s+|[\r\n]+", Options);
    private static readonly Regex StrictStart = new(
        @"\b(?:only (?:start|begin|implement) after|(?:start|begin|implement) only after|" +
        @"(?:do not|don't|must not|cannot) (?:start|begin|implement) (?:until|before))\b", Options);
    private static readonly Regex Start = new(
        @"\b(?:(?<after>(?:start|begin|implement) after)|(?<generic>(?:mandatory |required )?prerequisites?\s*:)|" +
        @"(?:merge|tracker) prerequisites?\s*:|" +
        @"(?<before>before (?:start(?:ing)?|(?:we|you|I) (?:start|begin)|implementation|work (?:starts|begins))\b)|" +
        @"(?<merge>(?:must|shall) (?:already )?(?:be |have |have been )?merged?(?: first)?[.!\s]*$))", Options);
    // Unlike advisory submission ordering, this explicitly names an after-merge gate owned by the operator.
    // Permit a reference-free Markdown heading before the label, as in issue #227.
    private static readonly Regex OperatorMerge = new(@"^(?:[^#]*·\s*)?operator sequencing\s*:\s*after\b", Options);
    private static readonly Regex Ordering = new(@"^(?:recommended|ordering only|operator[- ]only(?: sequencing)?)\s*:", Options);
    private static readonly Regex Delivery = new(@"\b(?:merge[ds]?|completed?|delivered|tracker)\b", Options);
    private static readonly Regex HistoricalDelivery = new(@"\bdelivered\s+by\s+(?:(?:issue|PR)\s+)?#[1-9][0-9]*\b", Options);
    private static readonly Regex DeliveryCondition = new(
        @"(?:#|/(?:issues|pull)/)[0-9]+\)?(?:\s+\(?tracker\)?)?\s+(?:(?:must|shall|already|be|been|has|have|is|are)\s+)*(?:merge[ds]?|completed?|delivered)\b|" +
        @"\bmerge\s+(?:(?:PR|issue)\s+)?#", Options);
    private const string TrackerLabel = @"\btracker(?:\s*:\s*|\s+)";
    private static readonly Regex TrackerPrefix = new(TrackerLabel + @"\(?#(?<id>[1-9][0-9]*)", Options);
    private static readonly Regex Reference = new(
        @"(?:(?:" + TrackerLabel + @"|(?:(?<pr>PR|pull request)|issue|[a-z]+-[0-9]+[a-z]?)\s+)\(?)?" +
        @"#(?<id>[1-9][0-9]*)(?:\s+(?:is (?:a|the) )?\(?(?<suffix>tracker)\b)?", Options);
    // Reject residual obligations rather than verifying just the recognizable subset of a compound start gate.
    private static readonly Regex Grammar = new(
        @"\b(?:and|the|all|of|has|have|is|are|been|be|must|shall|already|merge[ds]?|completed?|delivered|before|starting|start|work|" +
        @"implementation|begins|starts|issues|prerequisites?|mandatory|required)\b|[\s(),.:!]", Options);

    private static Match? DeliveryObligation(string sentence)
    {
        var operatorMerge = OperatorMerge.Match(sentence);
        if (operatorMerge.Success && Delivery.IsMatch(sentence[operatorMerge.Length..])) return operatorMerge;
        var strict = StrictStart.Match(sentence);
        if (strict.Success) return strict;
        var start = Start.Match(sentence);
        if (!start.Success) return null;
        // A submission-order label qualifies "merge first", not an explicit restriction on starting work.
        if ((start.Groups["after"].Success || start.Groups["merge"].Success) && Ordering.IsMatch(sentence)) return null;
        // A hook "delivered by #12" is a capability, not itself a delivery condition. Keep any other
        // delivery obligations in generic prerequisites, even if their grammar is unsupported.
        if (start.Groups["before"].Success) return DeliveryCondition.IsMatch(sentence) ? start : null;
        if (start.Groups["generic"].Success && !DeliveryCondition.IsMatch(sentence))
            sentence = HistoricalDelivery.Replace(sentence, "");
        return Delivery.IsMatch(sentence) ? start : null;
    }

    internal static (IReadOnlyList<DeliveryGate> Gates, bool Unsupported, IReadOnlySet<int> Trackers) Read(string text)
    {
        var gates = new HashSet<(int Number, bool PullRequest)>();
        var trackers = new HashSet<int>();
        foreach (var raw in Sentences.Split(text.Replace("**", "").Replace("`", "")))
        {
            var sentence = raw.TrimStart(' ', '-', '*');
            if (!sentence.Contains('#') && !sentence.Contains("/issues/", StringComparison.OrdinalIgnoreCase)
                && !sentence.Contains("/pull/", StringComparison.OrdinalIgnoreCase)) continue;

            // Labels anywhere in the frozen title/body can require stronger proof, but never declare a tracker's children.
            // In "#16 (tracker #12)" the label belongs to #12, not to the preceding reference.
            var prefixes = new HashSet<int>();
            foreach (Match prefix in TrackerPrefix.Matches(sentence))
            {
                prefixes.Add(prefix.Index);
                if (int.TryParse(prefix.Groups["id"].Value, out var number)) trackers.Add(number);
            }
            foreach (Match reference in Reference.Matches(sentence))
                if (reference.Groups["suffix"] is { Success: true } suffix && !prefixes.Contains(suffix.Index) &&
                    (reference.Index == 0 || !char.IsLetterOrDigit(sentence[reference.Index - 1])) &&
                    int.TryParse(reference.Groups["id"].Value, out var number)) trackers.Add(number);

            if (DeliveryObligation(sentence) is not { } start) continue;
            var references = sentence.Remove(start.Index, start.Length);
            if (OperatorMerge.IsMatch(sentence))
            {
                // Only syntactic issue labels and the explicit main-branch suffix are decoration.
                // Leave foreign references, alternatives and unknown requirements for the fail-closed grammar check.
                references = Regex.Replace(references, @"(#[1-9][0-9]*)\s+\([A-Z]+[0-9]*-[0-9]+[A-Z]?\)", "$1", Options);
                references = Regex.Replace(references, @"\s+into\s+main\s*$", "", Options);
            }
            var trackerList = start.Value.StartsWith("tracker", StringComparison.OrdinalIgnoreCase);
            var invalid = false;
            var rest = Reference.Replace(references, match =>
            {
                if (!int.TryParse(match.Groups["id"].Value, out var number) || gates.Count >= GitHubDelivery.Limit)
                    invalid = true;
                else
                {
                    if (trackerList) trackers.Add(number);
                    gates.Add((number, match.Groups["pr"].Success));
                }
                return "";
            });
            if (invalid || rest == references || Grammar.Replace(rest, "").Length != 0) return ([], true, trackers);
        }
        return (gates.Select(g => new DeliveryGate(g.Number, trackers.Contains(g.Number), g.PullRequest)).ToArray(), false, trackers);
    }
}
