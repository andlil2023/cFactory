namespace CFactory.Core.Metrics;

/// <summary>Source-finding observations, recorded assignment groups and excluded-review rows are distinct units.
/// Supported reduction describes observed structured grouping, not semantic defect identity or resolved work.</summary>
public sealed record ReliabilityPanelConsolidationSummary(int SourceFindings, int MappedSourceFindings,
    int SupportedSourceFindings, int SupportedGroups, int ConsolidatedGroups, int ConsolidatedSourceFindings,
    int UnknownMappingFindings, int ExcludedPanelReviews, int AssignmentRows, int DistinctAssignedGroups,
    int RepeatedAssignmentRows, int ContextOnlyAssignments, int InvalidAssignments, int UnavailablePanelRuns,
    int UnavailableAssignmentRuns, IReadOnlyDictionary<string, int> UnknownMappingByReason,
    IReadOnlyDictionary<string, int> UnknownGroupingByReason, IReadOnlyDictionary<string, int> ExcludedReviewsByReason)
{
    public int SourceReduction => SupportedSourceFindings - SupportedGroups;
    public int UnknownGroupingFindings => SourceFindings - SupportedSourceFindings;
    public double? ConsolidationRate => SupportedSourceFindings == 0 ? null : (double)SourceReduction / SupportedSourceFindings;
    public static ReliabilityPanelConsolidationSummary Empty { get; } = Count([]);

    public static ReliabilityPanelConsolidationSummary Count(IEnumerable<ReliabilityPanelConsolidationProjection> projections)
    {
        var inputs = projections.ToArray();
        var cases = inputs.SelectMany(p => p.Cases).ToArray();
        var source = cases.Where(c => c.FindingIndex.HasValue).ToArray();
        var supported = source.Where(c => c.Disposition is "consolidated" or "supported-singleton").ToArray();
        var consolidated = supported.Where(c => c.Disposition == "consolidated").ToArray();
        var unmapped = source.Where(c => c.Disposition is not ("consolidated" or "supported-singleton" or "unstructured-group")).ToArray();
        static int Groups(IEnumerable<ReliabilityPanelFindingCase> rows) => rows
            .GroupBy(c => (c.RunId, c.Round, c.GroupReviewId, c.GroupFindingIndex)).Count();
        return new(source.Length, source.Length - unmapped.Length, supported.Length, Groups(supported),
            Groups(consolidated), consolidated.Length, unmapped.Length, cases.Length - source.Length,
            inputs.Sum(p => p.AssignmentRows), inputs.Sum(p => p.DistinctAssignedGroups), inputs.Sum(p => p.RepeatedAssignmentRows),
            inputs.Sum(p => p.ContextOnlyAssignments), inputs.Sum(p => p.InvalidAssignments),
            inputs.Sum(p => p.UnavailablePanelRuns), inputs.Sum(p => p.UnavailableAssignmentRuns),
            Reasons(unmapped), Reasons(source.Where(c => c.Disposition is not ("consolidated" or "supported-singleton"))),
            Reasons(cases.Where(c => !c.FindingIndex.HasValue)));
    }

    private static IReadOnlyDictionary<string, int> Reasons(IEnumerable<ReliabilityPanelFindingCase> rows) => rows
        .GroupBy(c => c.Disposition).ToDictionary(g => g.Key, g => g.Count());
}
