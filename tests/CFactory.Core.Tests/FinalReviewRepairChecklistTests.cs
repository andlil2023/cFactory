namespace CFactory.Core.Tests;

public class FinalReviewRepairChecklistTests
{
    [Fact]
    public void Prompt_format_groups_members_and_retains_each_neighboring_case()
    {
        var selected = new[]
        {
            new FinalReviewRepairChecklist.Item("1:0", "Approval history", "Decision rule: Resolve rejection feedback\nCase: matching approval only\nExpected: retain details without link\nProof: approval-only pair assertion\nCase: cited approval only\nExpected: retain details without link\nProof: cited approval assertion"),
            new FinalReviewRepairChecklist.Item("2:criterion:AC9", "Legacy feedback", "Decision rule: Resolve rejection feedback\nCase: R99-B1 legacy prose and one rejection\nExpected: link rejection\nProof: legacy prose assertion")
        };
        var group = Assert.Single(FinalReviewRepairChecklist.GroupSelected(selected));
        Assert.Equal("Resolve rejection feedback", group.DecisionRule);
        Assert.Equal(new[] { "1:0", "2:criterion:AC9" }, group.Members.Select(m => m.Reference));
        var rendered = FinalReviewRepairChecklist.Render(selected);
        Assert.Contains(selected[0].FixOrReason!, rendered);
        Assert.Contains(selected[1].FixOrReason!, rendered);
    }

    [Fact]
    public void Selected_cases_are_grouped_by_explicit_decision_not_file_or_reviewer()
    {
        const string rule = "Resolve rejection feedback";
        static FinalReviewRepairChecklist.Item Case(string id, string input, string expected, string proof) =>
            new(id, "Feedback in RunDetailPage.cs", $"Decision rule: {rule}\nCase: {input}\nExpected: {expected}\nProof: {proof}");
        var cases = new[]
        {
            Case("1:0", "unique rejection then approval, no citation", "link rejection", "Older_feedback_prefers_the_only_rejection_over_a_later_approval"),
            Case("2:0", "two rejections, no citation", "retain details without link; never pick latest", "Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details"),
            Case("2:1", "two rejections, valid explicit citation", "link cited rejection", "Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details"),
            Case("3:0", "R99-B1 structured missing citation, another matching rejection", "retain details without link or fallback", "Missing_cited_execution_preserves_details"),
            Case("3:criterion:AC8", "approval only, matching pair or cited approval", "retain details without link in both cases", "Approval_for_same_pair_does_not_replace_rejection_details"),
            Case("4:0", "R99-B1 legacy prose, one matching rejection", "link unique rejection", "Legacy_prose_starting_with_checklist_token_links_to_only_rejection"),
            new FinalReviewRepairChecklist.Item("4:1", "Other problem in RunDetailPage.cs", "Decision rule: Validate permissions\nCase: denied user\nExpected: reject\nProof: permission test"),
            new FinalReviewRepairChecklist.Item("5:0", "Old finding", "Old fix"),
            new FinalReviewRepairChecklist.Item("5:criterion:AC1", "AC1", "Old reason", [new("old.cs", 3, "existing evidence")])
        };
        var groups = FinalReviewRepairChecklist.GroupSelected(cases);
        Assert.Equal(4, groups.Count);
        Assert.Equal(rule, groups[0].DecisionRule);
        Assert.Equal(cases.Take(6).Select(c => c.Reference), groups[0].Members.Select(c => c.Reference));
        Assert.Equal("4:1", Assert.Single(groups[1].Members).Reference);
        Assert.Null(groups[2].DecisionRule);
        Assert.Null(groups[3].DecisionRule);
        var rendered = FinalReviewRepairChecklist.Render(cases);
        foreach (var item in cases)
        {
            Assert.Contains(item.Reference, rendered);
            Assert.Contains(item.Problem, rendered);
            Assert.Contains(item.FixOrReason!, rendered);
        }
        Assert.Contains("old.cs:3 — existing evidence", rendered);
        Assert.DoesNotContain("Proof:", FinalReviewRepairChecklist.Render(cases.Skip(7)));
        Assert.Single(FinalReviewRepairChecklist.GroupSelected([cases[0]]));
        Assert.DoesNotContain("2:0", FinalReviewRepairChecklist.Render([cases[0]]));
    }
}
