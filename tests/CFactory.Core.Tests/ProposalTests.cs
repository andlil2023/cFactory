using CFactory.Core;

namespace CFactory.Core.Tests;

public class ProposalTests
{
    private static Run RunOf(string source, string text = "Snapshot body.") =>
        new(7, source, "Title", PbiSnapshot.Create(text), RunState.NeedsClarification, null, DateTimeOffset.UnixEpoch, null, null);

    private static Criterion Crit(string id, string text) => new(id, text, null, CriterionCheck.Review, null);

    private static Specification Spec(IReadOnlyList<Criterion>? criteria = null, IReadOnlyList<Gap>? gaps = null,
        SpecificationOutcome outcome = SpecificationOutcome.Clear) =>
        new(1, outcome, "S", criteria ?? [Crit("AC1", "First."), Crit("AC2", "Second.")],
            gaps ?? [new Gap(GapSeverity.Note, "AC1", "Which one?", "The first.")], []);

    [Fact]
    public void A_pbi_run_with_criteria_and_a_note_has_a_proposal()
    {
        var (proposal, reason) = Proposal.For(RunOf("pbi:1234", "The PBI text."), Spec());

        Assert.Null(reason);
        Assert.Equal(1234, proposal!.PbiId);
        Assert.Equal("The PBI text.", proposal.SnapshotText);
        Assert.Equal(["First.", "Second."], proposal.Criteria);
        Assert.Empty(proposal.BlockingGaps);
    }

    [Fact]
    public void Blocking_gaps_are_listed_beside_the_criteria()
    {
        var spec = Spec(gaps: [new Gap(GapSeverity.Note, null, "Minor.", null), new Gap(GapSeverity.Blocking, "AC2", "Which button?", null)]);

        var (proposal, _) = Proposal.For(RunOf("pbi:5"), spec);

        Assert.Equal(["Which button?"], proposal!.BlockingGaps);
        Assert.Equal(2, proposal.Criteria.Count);
    }

    [Theory]
    [InlineData("text", true, true, true, "Run #7 is not a PBI run, so there is no PBI to update.")]
    [InlineData("pbi:abc", true, true, true, "Run #7 is not a PBI run, so there is no PBI to update.")]
    [InlineData("pbi:12", false, true, true, "Run #7 has no specification.")]
    [InlineData("pbi:12", true, false, true, "Run #7 has no restated criteria.")]
    [InlineData("pbi:12", true, true, false, "Run #7 has no gaps, so there is nothing to propose.")]
    public void Each_missing_part_gives_its_reason(string source, bool hasSpec, bool hasCriteria, bool hasGaps, string expected)
    {
        var spec = hasSpec ? Spec(criteria: hasCriteria ? null : [], gaps: hasGaps ? null : []) : null;

        var (proposal, reason) = Proposal.For(RunOf(source), spec);

        Assert.Null(proposal);
        Assert.Equal(expected, reason);
    }

    private static readonly Gap FactoryNote = new(GapSeverity.Note, null,
        "Large PBI: the plan uses all 8 tasks allowed by maxTasks.", "The tasks may be larger than one commit.");

    [Fact]
    public void The_factory_note_alone_gives_no_proposal()
    {
        var (proposal, reason) = Proposal.For(RunOf("pbi:12"), Spec(gaps: [FactoryNote]));

        Assert.Null(proposal);
        Assert.Equal("Run #7 has no gaps, so there is nothing to propose.", reason);
    }

    [Fact]
    public void The_factory_note_beside_a_real_gap_does_not_change_the_proposal()
    {
        var gaps = new[] { new Gap(GapSeverity.Blocking, "AC2", "Which button?", null) };
        var (without, _) = Proposal.For(RunOf("pbi:5"), Spec(gaps: gaps));

        var (with, reason) = Proposal.For(RunOf("pbi:5"), Spec(gaps: [FactoryNote, .. gaps]));

        Assert.Null(reason);
        Assert.Equal(without!.Criteria, with!.Criteria);
        Assert.Equal(["Which button?"], with.BlockingGaps);
        Assert.Equal(without.BlockingGaps, with.BlockingGaps);
    }

    [Fact]
    public void A_proceed_run_has_the_proposal_of_its_specification()
    {
        var spec = Spec(outcome: SpecificationOutcome.Proceeded,
            gaps: [new Gap(GapSeverity.Blocking, "AC1", "Which?", null, Accepted: true)]);

        var (proposal, reason) = Proposal.For(RunOf("pbi:9") with { ProceedsFrom = 3 }, spec);

        Assert.Null(reason);
        Assert.Equal(["Which?"], proposal!.BlockingGaps);
    }
}
