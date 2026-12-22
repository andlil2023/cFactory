namespace CFactory.Contracts;

/// <summary>Safe source/group references only; a null FindingIndex denotes an excluded review document.
/// TaskNumber is the lowest historical task number of an identical-set assignment group, not current ownership.</summary>
public sealed record ReliabilityPanelFindingCaseDto(long RunId, int? Round, long ReviewId, int? FindingIndex,
    int? TaskNumber, long? GroupReviewId, int? GroupFindingIndex, string Disposition);

/// <summary>Location of an assignment-evidence problem, without raw references, descriptions or payloads.</summary>
public sealed record ReliabilityPanelAssignmentIssueDto(long RunId, int RowIndex, int? TaskNumber, int? ReferenceIndex, string Reason);

/// <summary>Reduction counts source finding observations merged into supported recorded groups, not resolved defects
/// or saved executions. Mere co-assignment is not consolidation. Summary populations are complete; contributor and
/// issue arrays are bounded HTTP samples and empty on the compact link.</summary>
public sealed record ReliabilityPanelConsolidationDto(int SourceFindings, int MappedSourceFindings,
    int SupportedSourceFindings, int SupportedGroups, int ConsolidatedGroups, int ConsolidatedSourceFindings,
    int UnknownMappingFindings, int ExcludedPanelReviews, int AssignmentRows, int DistinctAssignedGroups,
    int RepeatedAssignmentRows, int ContextOnlyAssignments, int InvalidAssignments, int UnavailablePanelRuns,
    int UnavailableAssignmentRuns, IReadOnlyDictionary<string, int> UnknownMappingByReason,
    IReadOnlyDictionary<string, int> UnknownGroupingByReason, IReadOnlyDictionary<string, int> ExcludedReviewsByReason)
{
    public int SourceReduction => SupportedSourceFindings - SupportedGroups;
    public int UnknownGroupingFindings => SourceFindings - SupportedSourceFindings;
    public double? ConsolidationRate => SupportedSourceFindings == 0 ? null : (double)SourceReduction / SupportedSourceFindings;
    public IReadOnlyList<ReliabilityPanelFindingCaseDto> Cases { get; init; } = [];
    public IReadOnlyList<ReliabilityPanelAssignmentIssueDto> AssignmentIssues { get; init; } = [];
    public int TotalFindingCases => SourceFindings + ExcludedPanelReviews;
    public int TotalAssignmentIssues { get; init; }
    public bool CasesTruncated => Cases.Count < TotalFindingCases;
    public bool AssignmentIssuesTruncated => AssignmentIssues.Count < TotalAssignmentIssues;
    internal static ReliabilityPanelConsolidationDto Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        new Dictionary<string, int>(), new Dictionary<string, int>(), new Dictionary<string, int>());
}
