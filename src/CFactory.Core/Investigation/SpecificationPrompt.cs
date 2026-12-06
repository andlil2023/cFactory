using System.Text.Encodings.Web;
using System.Text.Json;

namespace CFactory.Core;

/// <summary>How a run's specification appears in an agent's prompt.</summary>
public static class SpecificationPrompt
{
    public const int MaxAreas = 50;

    // Relaxed escaping keeps "<" readable; the closing tag is escaped by hand below.
    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// The &lt;specification&gt; block: outcome, summary, criteria, gaps and areas as indented JSON. Every criterion and
    /// gap is kept; areas beyond <see cref="MaxAreas"/> are cut and counted in areasLeftOut. The criterion's source is
    /// not part of the block. A "&lt;/specification&gt;" inside the JSON is escaped.
    /// </summary>
    public static string Block(Specification specification)
    {
        var nl = Environment.NewLine;
        var json = JsonSerializer.Serialize(new
        {
            outcome = Outcome(specification.Outcome),
            summary = specification.Summary,
            criteria = specification.Criteria.Select(c => new
            {
                id = c.Id,
                text = c.Text,
                check = RulePrompt.Lower(c.Check),
                how = c.How,
                verification = c.Verification ?? VerificationPlan.Unknown,
            }),
            gaps = specification.Gaps.Select(g => new
            {
                severity = RulePrompt.Lower(g.Severity),
                criterion = g.Criterion,
                problem = g.Problem,
                assumption = g.Assumption,
                accepted = g.Accepted,
            }),
            areas = specification.Areas.Take(MaxAreas).Select(a => new { path = a.Path, why = a.Why }),
            areasLeftOut = Math.Max(0, specification.Areas.Count - MaxAreas),
        }, Indented);

        // The same escaping as the snapshot's </pbi>: the stored specification is never changed.
        var escaped = json.Replace("</specification>", @"<\/specification>", StringComparison.Ordinal);
        return "<specification>" + nl + escaped + nl + "</specification>";
    }

    // The words used in the database.
    private static string Outcome(SpecificationOutcome outcome) => outcome switch
    {
        SpecificationOutcome.NeedsClarification => "needs-clarification",
        _ => RulePrompt.Lower(outcome),
    };
}
