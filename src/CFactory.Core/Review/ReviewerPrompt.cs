using System.Globalization;

namespace CFactory.Core;

/// <summary>The prompt of one panel reviewer: its focus, then the frame, then the previous round, then the contract.</summary>
public static class ReviewerPrompt
{
    private const string Contract =
        "Finish with your verdict: one JSON object in this form: " +
        "{\"summary\": \"...\", \"findings\": [{\"severity\": \"must\", \"rule\": null, \"file\": \"src/A.cs\", " +
        "\"line\": 1, \"problem\": \"...\", \"fix\": \"...\"}]}. severity is \"must\" for a problem that has to be " +
        "fixed, \"should\" for advice. rule is the id of the rule the finding breaks, or null. line may be null. " +
        "End your answer with that JSON object and write nothing after it.";

    public static string Build(string focus, string frame, ReviewDecision? previous, IReadOnlyList<Review> previousRound,
        bool acceptance = false)
    {
        var nl = Environment.NewLine;
        var parts = new List<string> { "## Your focus" + nl + nl + focus.Trim(), ReviewRoundGuidance.Build(previous is not null), frame };
        if (previous is not null)
        {
            var section = new List<string> { "## Previous round",
                "Account for each sent-back blocker in your summary. Focus on repairs, without waiving unmet acceptance criteria. " +
                "For a newly discovered blocker give a concrete failure or missing required evidence; do not demand a stronger test for behavior already proved." };

            var sent = previous.Selected.Select(r => Resolve(r, previousRound)).ToList();
            var dismissed = previous.Dismissed.Select(r => Resolve(r, previousRound)).ToList();
            if (sent.Count > 0)
            {
                section.Add("Sent back to the implementer:");
                section.AddRange(sent.Select(t => "- " + t));
            }
            if (dismissed.Count > 0)
            {
                section.Add("Dismissed by the developer (do not raise again unless the fix made them worse):");
                section.AddRange(dismissed.Select(t => "- " + t));
            }
            parts.Add(string.Join(nl, section));
            parts.Add("For each selected actionable ID, include the original ID, resolved or unresolved disposition, and a reason based on the checked case and branch evidence in the verdict summary. Check the checklist assertions independently; neither a repair claim nor absence of a repeated finding proves resolution. Continue to report new Must findings and unmet criteria.");
        }
        else parts.Add("On this first review, report all evidenced blockers together.");
        parts.Add("For each actionable blocker keep a separate finding or unmet criterion. In its finding fix or criterion reason, " +
            "when applicable use the following separate lines (inside a JSON string encode each newline as \\n):" + nl +
            "Decision rule: <behavioral decision>" + nl +
            "Case: <distinguishing input>" + nl +
            "Expected: <outcome>" + nl +
            "Proof: Proof target: <test or concrete observation target>; Proof boundary: <when or where observed>; <test assertion or concrete observation>" + nl +
            "Use explicit Proof target and Proof boundary labels when supported by evidence; use the same literal anchors for the same evidenced obligation. " +
            "Do not guess missing anchors; unstructured proof remains valid but cannot establish automatic equivalence. " +
            "Include each evidenced neighboring input relevant to the blocker, repeating Case, Expected and Proof lines " +
            "for each input with its own outcome and proof within the same item. Use the same explicit decision rule " +
            "for related cases, not the repository rule ID. Describe only cases and proof supported by evidence; " +
            "leave these lines out when unknown. Keep the original problem and fix or reason readable.");
        if (!acceptance) parts.Add(Contract);
        return string.Join(nl + nl, parts);
    }

    // A reference is "<reviewId>:<index>" or "<reviewId>:criterion:<id>"; anything unresolved is shown as given.
    private static string Resolve(string reference, IReadOnlyList<Review> round)
    {
        var bits = reference.Split(':', 3);
        if (bits.Length < 2 || !long.TryParse(bits[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return reference;
        var review = round.FirstOrDefault(r => r.Id == id);
        if (review is null) return reference;
        if (bits.Length == 3 && bits[1] == "criterion")
        {
            var c = review.Criteria.FirstOrDefault(x => string.Equals(x.Id, bits[2], StringComparison.OrdinalIgnoreCase));
            return c is null ? reference : $"{reference}: {c.Reason}";
        }
        if (bits.Length == 2 && int.TryParse(bits[1], NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
            index < review.Findings.Count)
        {
            var finding = review.Findings[index];
            var location = finding.File is not null ? $" ({finding.File}" : finding.Line is not null ? " (" : "";
            if (finding.Line is not null)
                location += (finding.File is not null ? ":" : "line ") + finding.Line.Value.ToString(CultureInfo.InvariantCulture);
            if (location.Length > 0) location += ")";
            return $"{reference}: {finding.Problem}{location}";
        }
        return reference;
    }
}
