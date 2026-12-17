namespace CFactory.Core;

/// <summary>Persisted on the rejection, so a pause cannot turn the same decision into another edit.</summary>
public sealed record ReviewStall(long Original, long FirstRepair, long SecondRepair, string[] OutstandingIds,
    string? LastStrategy, string? RepairDelta)
{
    internal string Diagnostic => $"Unchanged review cases across executions {Original}, {FirstRepair}, {SecondRepair}: " +
        string.Join(", ", OutstandingIds) + ". Stop ordinary retries; change the repair approach or clarify the unresolved cases.";

    internal static ReviewStall? Detect(Review current, IReadOnlyList<Review> history, IReadOnlyList<AttemptFeedback> feedback,
        string? strategy, string? delta)
    {
        if (current is not { Task: not null, Approved: false, Round: null, Reviewer: null }) return null;
        var previous = history.Where(r => r.Task == current.Task && r.Reviewer is null && r.Round is null)
            .OrderByDescending(r => r.ExecutionId).Take(2).ToArray();
        if (previous.Length != 2 || previous[0].ExecutionId >= current.ExecutionId || previous[1].ExecutionId >= previous[0].ExecutionId)
            return null;
        var last = feedback.TakeLast(2).Reverse().ToArray();
        for (var i = 0; i < 2; i++)
        {
            var review = previous[i];
            if (review.Approved || review.Attempt != current.Attempt - i - 1 || last.Length <= i ||
                last[i] is not { Source: ReviewFeedback.Source, Reason: ReviewFeedback.Reason } ||
                last[i].ReviewExecutionId != review.ExecutionId || last[i].Attempt != review.Attempt) return null;
        }

        // Both links must be bijections. A resolved item, split, new regression,
        // changed case or ambiguous legacy mapping is not proof of stagnation.
        var before = TaskReviewHandoff.Blockers(previous[1]).Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
        var middle = TaskReviewHandoff.Blockers(previous[0]).ToDictionary(b => b.Id, b => b.Finding, StringComparer.Ordinal);
        var latest = TaskReviewHandoff.Blockers(current).ToArray();
        if (latest.Length == 0 || latest.Length != middle.Count || middle.Count != before.Count) return null;
        foreach (var blocker in latest)
        {
            if (blocker.Finding is not { Origin: "unresolved", Recheck: { } link } ||
                !middle.Remove(link.PriorBlockerId, out var prior) || prior is not { Origin: "unresolved", Recheck: { } priorLink } ||
                !before.Remove(priorLink.PriorBlockerId) || link.Trigger != priorLink.Trigger || link.Failure != priorLink.Failure ||
                string.IsNullOrWhiteSpace(link.Trigger) || string.IsNullOrWhiteSpace(link.Failure)) return null;
        }
        static string? Bound(string? text) => text is { Length: > 4000 } ? text[..4000] + "… [truncated]" : text;
        return new(previous[1].ExecutionId, previous[0].ExecutionId, current.ExecutionId,
            latest.Select(b => b.Id).ToArray(), Bound(strategy), Bound(delta));
    }
}
