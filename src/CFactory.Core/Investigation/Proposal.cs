using System.Globalization;

namespace CFactory.Core;

/// <summary>The restated criteria of a PBI run, which a script may write back to the PBI. BlockingGaps are what the investigator could not settle.</summary>
public sealed record Proposal(int PbiId, string SnapshotText, IReadOnlyList<string> Criteria, IReadOnlyList<string> BlockingGaps)
{
    /// <summary>The proposal, or null with the reason there is none.</summary>
    public static (Proposal? Proposal, string? Reason) For(Run run, Specification? specification)
    {
        const string prefix = "pbi:";
        if (!run.Source.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(run.Source.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var pbiId))
            return (null, $"Run #{run.Id} is not a PBI run, so there is no PBI to update.");
        if (specification is null) return (null, $"Run #{run.Id} has no specification.");
        if (specification.Criteria.Count == 0) return (null, $"Run #{run.Id} has no restated criteria.");
        if (specification.Gaps.Count == 0) return (null, $"Run #{run.Id} has no gaps, so there is nothing to propose.");

        return (new Proposal(pbiId, run.Snapshot.Text, [.. specification.Criteria.Select(c => c.Text)],
            [.. specification.Gaps.Where(g => g.Severity == GapSeverity.Blocking).Select(g => g.Problem)]), null);
    }
}
