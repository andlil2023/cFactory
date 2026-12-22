namespace CFactory.Core.Metrics;

/// <summary>Separate finding-observation, excluded-review and outer-repair-execution populations.
/// Changed candidate state is not semantic progress; recurrence is not a no-progress verdict.</summary>
public sealed record ReliabilityConvergenceSummary(int LinkedRecurringFindings, int UnknownRecurrenceFindings,
    int ExcludedRecurrenceReviews, int RepairAttempts, int UnchangedCandidateAttempts, int ChangedCandidateAttempts,
    int UnknownRepairAttempts, IReadOnlyDictionary<string, int> UnknownRecurrenceByReason,
    IReadOnlyDictionary<string, int> ExcludedReviewsByReason, IReadOnlyDictionary<string, int> UnknownRepairsByReason)
{
    public static ReliabilityConvergenceSummary Empty { get; } = Count([], []);

    public static ReliabilityConvergenceSummary Count(IEnumerable<ReliabilityRecurrenceCase> recurrence,
        IEnumerable<ReliabilityRepairComparisonCase> repairs)
    {
        var findings = recurrence.ToArray();
        var attempts = repairs.ToArray();
        var unknownFindings = findings.Where(c => c.FindingIndex.HasValue && c.Disposition != "linked-recurrence").ToArray();
        var excluded = findings.Where(c => !c.FindingIndex.HasValue).ToArray();
        var unknownRepairs = attempts.Where(c => c.Disposition is not ("unchanged-candidate" or "changed-candidate")).ToArray();
        return new(findings.Count(c => c.FindingIndex.HasValue && c.Disposition == "linked-recurrence"),
            unknownFindings.Length, excluded.Length, attempts.Length,
            attempts.Count(c => c.Disposition == "unchanged-candidate"), attempts.Count(c => c.Disposition == "changed-candidate"),
            unknownRepairs.Length, Reasons(unknownFindings.Select(c => c.Disposition)),
            Reasons(excluded.Select(c => c.Disposition)), Reasons(unknownRepairs.Select(c => c.Disposition)));
    }

    private static IReadOnlyDictionary<string, int> Reasons(IEnumerable<string> values) =>
        values.GroupBy(value => value).ToDictionary(group => group.Key, group => group.Count());
}
