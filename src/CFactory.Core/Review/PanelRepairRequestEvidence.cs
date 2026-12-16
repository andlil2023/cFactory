using System.Text.Json;

namespace CFactory.Core;

/// <summary>Optional access to the persisted, task-local panel selection.</summary>
public interface IPanelRepairAssignmentReader
{
    Task<PanelRepairAssignment?> GetPanelRepairAssignmentAsync(long runId, int taskNumber);
}

/// <summary>Projects source records, not rendered feedback, into the implementation request.</summary>
public static class PanelRepairRequestEvidence
{
    public static string Render(PanelRepairAssignment assignment, IReadOnlyList<Review> reviews, int round)
    {
        Review Source(ReviewItemRef reference) => reviews.Single(r => r.Id == reference.ReviewId && r.Round == round && r.Task is null);
        var findings = assignment.Findings.Select(text =>
        {
            var reference = ReviewItemRef.Parse(text);
            if (reference is not { Kind: ReviewItemKind.Finding, Index: >= 0 })
                throw new InvalidOperationException($"Invalid panel finding reference: {text}");
            var review = Source(reference);
            return new { Reference = text, review.Reviewer, Finding = review.Findings[reference.Index!.Value] };
        }).ToArray();
        var criteria = assignment.CriterionContext.Select(text =>
        {
            var reference = ReviewItemRef.Parse(text);
            if (reference is not { Kind: ReviewItemKind.Criterion })
                throw new InvalidOperationException($"Invalid panel criterion reference: {text}");
            var review = Source(reference);
            return new { Reference = text, review.Reviewer, Criterion = review.Criteria.Single(c => string.Equals(new ReviewItemRef(review.Id, ReviewItemKind.Criterion, null, c.Id).ToString(), text, StringComparison.Ordinal)) };
        }).ToArray();
        return "\n\nPanel repair source evidence (JSON). AssignedFindings are obligations; CriterionContext is context, not independent finding obligations. Verification and independent review remain required.\n" +
            JsonSerializer.Serialize(new { AssignedFindings = findings, CriterionContext = criteria }) + "\n";
    }
}
