namespace CFactory.Core.Tests;

public class AutomaticPanelAssignmentConstructionTests
{
    private const string Equivalent = "Decision rule: Repair\nCase: input\nExpected: output\nProof target: test\nProof boundary: unit";
    private const string Independent = "Decision rule: Repair\nCase: other\nExpected: output\nProof target: test\nProof boundary: unit";
    private const string Ambiguous = "Decision rule: Repair\nCase: input\nExpected: output";

    private static ReviewFinding Finding(string problem, string fix, RuleSeverity severity = RuleSeverity.Must) =>
        new(severity, null, null, null, problem, fix);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Assignments_follow_selected_source_ownership_and_include_context_on_each_group(bool withCriterion)
    {
        var reviews = new[]
        {
            new Review(1, 1, false, "first", [],
                [Finding("advice", Equivalent, RuleSeverity.Should), Finding("first", Equivalent),
                 Finding("sibling", Equivalent), Finding("dismissed", Equivalent), Finding("independent", Independent)],
                Criteria: [new CriterionResult("AC9", false, "missing")]) { Id = 101 },
            new Review(1, 2, false, "second", [],
                [Finding("equivalent", Equivalent), Finding("ambiguous one", Ambiguous), Finding("ambiguous two", Ambiguous),
                 Finding("loose", "plain fix")]) { Id = 202 }
        };
        static FinalReviewRepairChecklist.Item Selected(Review review, int index) =>
            new($"{review.Id}:{index}", review.Findings[index].Problem, review.Findings[index].Fix);
        var selected = new List<FinalReviewRepairChecklist.Item>
        {
            Selected(reviews[0], 1), Selected(reviews[1], 0), Selected(reviews[0], 4),
            Selected(reviews[1], 1), Selected(reviews[1], 2), Selected(reviews[1], 3)
        };
        if (withCriterion)
        {
            var criterion = reviews[0].Criteria[0];
            selected.Add(new($"{reviews[0].Id}:criterion:{criterion.Id}", criterion.Id, criterion.Reason));
        }

        var groups = AutomaticFinalReviewRepair.GroupTasks(selected);
        var assignments = AutomaticFinalReviewRepair.BuildAssignments(groups);
        var expected = new[] { new[] { "101:1", "202:0" }, new[] { "101:4" },
            new[] { "202:1" }, new[] { "202:2" }, new[] { "202:3" } };
        Assert.Equal(expected.Length, assignments.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(expected[i], assignments[i].Findings);
            Assert.Equal(withCriterion ? new[] { "101:criterion:AC9" } : Array.Empty<string>(), assignments[i].CriterionContext);
            foreach (var reference in assignments[i].Findings)
            {
                var parsed = ReviewItemRef.Parse(reference)!;
                var review = reviews.Single(r => r.Id == parsed.ReviewId);
                var source = review.Findings[parsed.Index!.Value];
                Assert.Contains(selected, item => item.Reference == reference && item.Problem == source.Problem && item.FixOrReason == source.Fix);
            }
        }
        if (withCriterion)
        {
            var reference = ReviewItemRef.Parse(Assert.Single(assignments[0].CriterionContext))!;
            Assert.Equal(reviews[0].Id, reference.ReviewId);
            Assert.Equal(reviews[0].Criteria[0].Id, reference.CriterionId);
        }
        var drafts = AutomaticFinalReviewRepair.BuildTasks(1, selected, reviews, null, []);
        Assert.Equal(assignments.Count, drafts.Count);
        for (var i = 0; i < drafts.Count; i++)
        {
            Assert.NotNull(drafts[i].PanelAssignment);
            Assert.Equal(assignments[i].Findings, drafts[i].PanelAssignment!.Findings);
            Assert.Equal(assignments[i].CriterionContext, drafts[i].PanelAssignment!.CriterionContext);
        }
    }

    [Fact]
    public void Criterion_only_group_is_context_not_a_finding()
    {
        var review = new Review(1, 1, false, "criterion", [], [],
            Criteria: [new CriterionResult("AC7", false, "missing")]) { Id = 303 };
        var criterion = review.Criteria[0];
        var selected = new[] { new FinalReviewRepairChecklist.Item($"{review.Id}:criterion:{criterion.Id}", criterion.Id, criterion.Reason) };
        var assignment = Assert.Single(AutomaticFinalReviewRepair.BuildAssignments(AutomaticFinalReviewRepair.GroupTasks(selected)));
        Assert.Empty(assignment.Findings);
        Assert.Equal(new[] { "303:criterion:AC7" }, assignment.CriterionContext);
        var parsed = ReviewItemRef.Parse(Assert.Single(assignment.CriterionContext))!;
        Assert.Equal(review.Id, parsed.ReviewId);
        Assert.Equal(criterion.Id, parsed.CriterionId);
        var draftAssignment = Assert.Single(AutomaticFinalReviewRepair.BuildTasks(1, selected, [review], null, [])).PanelAssignment;
        Assert.NotNull(draftAssignment);
        Assert.Empty(draftAssignment.Findings);
        Assert.Equal(assignment.CriterionContext, draftAssignment.CriterionContext);
    }
}
