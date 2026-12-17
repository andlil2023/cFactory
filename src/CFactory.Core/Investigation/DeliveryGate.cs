using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Recognize explicit start conditions, not every reference in a GitHub issue. Never parse proof from prose.</summary>
internal sealed record DeliveryGate(int Number, bool Tracker, bool PullRequest)
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    private static readonly Regex Sentences = new(@"[.!?;]\s+|[\r\n]+", Options);
    private static readonly Regex Start = new(
        @"\b(?:(?:only )?(?:start|begin|implement) (?:only )?after|(?:do not|don't|must not|cannot) (?:start|begin|implement) until|" +
        @"(?:mandatory |required |merge |tracker )?prerequisites?\s*:|before (?:start(?:ing)?|implementation|work (?:starts|begins))\b|" +
        @"(?:must|shall) (?:be |have |have been )?merged?(?: first)?[.\s]*$)", Options);
    private static readonly Regex Ordering = new(@"^(?:recommended|ordering only|operator[- ]only(?: sequencing)?)\s*:\s*$", Options);
    private static readonly Regex Delivery = new(@"\b(?:merge[ds]?|completed?|delivered|tracker)\b", Options);
    private static readonly Regex Reference = new(
        @"(?:(?:(?<tracker>tracker)|(?<pr>PR|pull request)|issue|[a-z]+-[0-9]+[a-z]?)\s+\(?)?" +
        @"#(?<id>[1-9][0-9]*)(?:\s+\(?(?<suffix>tracker))?", Options);
    // Reject residual obligations rather than verifying just the recognizable subset of a compound start gate.
    private static readonly Regex Grammar = new(
        @"\b(?:and|the|all|of|has|have|is|are|been|be|must|shall|merge[ds]?|completed?|delivered|before|starting|start|work|" +
        @"implementation|begins|starts|issues|prerequisites?|mandatory|required)\b|[\s(),.:]", Options);

    internal static (IReadOnlyList<DeliveryGate> Gates, bool Unsupported) Read(string text)
    {
        var gates = new HashSet<DeliveryGate>();
        foreach (var raw in Sentences.Split(text.Replace("**", "").Replace("`", "")))
        {
            var sentence = raw.TrimStart(' ', '-', '*');
            if (!sentence.Contains('#') && !sentence.Contains("/issues/", StringComparison.OrdinalIgnoreCase)
                && !sentence.Contains("/pull/", StringComparison.OrdinalIgnoreCase)) continue;
            var start = Start.Match(sentence);
            if (!start.Success || (!Delivery.IsMatch(sentence) && !start.Value.Contains("only", StringComparison.OrdinalIgnoreCase)
                && !start.Value.Contains("until", StringComparison.OrdinalIgnoreCase))) continue;

            // A recommendation to start after a merge is not a requirement to start *only* after it.
            if (start.Value.EndsWith(" after", StringComparison.OrdinalIgnoreCase) &&
                !start.Value.Contains("only", StringComparison.OrdinalIgnoreCase) && Ordering.IsMatch(sentence[..start.Index])) continue;

            var references = sentence.Remove(start.Index, start.Length);
            var trackerList = start.Value.StartsWith("tracker", StringComparison.OrdinalIgnoreCase);
            var invalid = false;
            var rest = Reference.Replace(references, match =>
            {
                if (!int.TryParse(match.Groups["id"].Value, out var number) || gates.Count >= GitHubDelivery.Limit)
                    invalid = true;
                else
                    gates.Add(new(number, trackerList || match.Groups["tracker"].Success || match.Groups["suffix"].Success,
                        match.Groups["pr"].Success));
                return "";
            });
            if (invalid || rest == references || Grammar.Replace(rest, "").Length != 0) return ([], true);
        }
        return (gates.ToArray(), false);
    }
}
