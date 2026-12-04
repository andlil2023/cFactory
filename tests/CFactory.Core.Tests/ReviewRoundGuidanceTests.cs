using CFactory.Core;

namespace CFactory.Core.Tests;

public class ReviewRoundGuidanceTests
{
    private static Run Run() => new(7, "pbi:42", "title", PbiSnapshot.Create("PBI"), RunState.Running, null,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, "r", @"C:\repos\r");

    private static Review Earlier() => new Review(1, 5, false, "s", [],
        [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "First blocker", null),
         new ReviewFinding(RuleSeverity.Must, null, "b.cs", 2, "Second blocker", null)]) { Id = 7, Round = 1 };

    private static void Common(string prompt)
    {
        Assert.Contains("On the first review, report every blocking problem you can find. Each rejection costs the implementer a full attempt from a limited budget.", prompt);
        Assert.Contains("A must finding must trace to an acceptance criterion, a rule you were given, a recorded specification assumption, or a concrete defect with evidence.", prompt);
        Assert.Contains("Hardening against threats or loads the PBI does not state is should", prompt);
    }

    private static void Repair(string prompt)
    {
        Assert.Contains("First check each earlier must finding against the current code and say in the summary, for each one, whether it is resolved.", prompt);
        Assert.Contains("A new must is allowed only for a regression introduced since the previous review, or a concrete defect with evidence: a broken acceptance criterion, a security problem, data loss or a crash.", prompt);
        Assert.Contains("Provide the regression or concrete evidence supporting a new blocker, including for always-must cases.", prompt);
        Assert.Contains("This limit also applies to observations that would have been must findings on the first review, including always-must cases. Report late observations outside these categories as should.", prompt);
        Assert.DoesNotContain("Evidenced always-must cases remain blocking even when first discovered late", prompt);
        Assert.Contains("Never downgrade such a defect because it was noticed late.", prompt);
        Assert.Contains("Do not contradict an earlier finding without showing why the earlier finding was wrong.", prompt);
    }

    [Fact]
    public void Final_fix_first_and_repair_prompts_keep_legacy_round_guidance_and_history()
    {
        var first = ReviewPrompt.Build(Run(), [], [], [], "", []);
        Common(first);
        Assert.Contains(ReviewPrompt.MustCases, first);
        Assert.DoesNotContain("<previous_reviews>", first);
        Assert.DoesNotContain("First check each earlier must", first);
        var repair = ReviewPrompt.Build(Run(), [], [], [], "", [Earlier()]);
        Common(repair);
        Repair(repair);
        Assert.Contains(ReviewPrompt.RepairInstructions, repair);
        Assert.DoesNotContain("unresolved.trigger", repair);
        Assert.Contains("<previous_reviews>", repair);
        Assert.Contains("First blocker", repair);
        Assert.Contains("Second blocker", repair);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Panel_roles_keep_frame_focus_and_decisions_on_both_rounds(bool acceptance)
    {
        var frame = FinalReviewPrompt.Build(Run(), [], [], "", null, [], []);
        var first = ReviewerPrompt.Build("MY FOCUS", frame, null, [], acceptance);
        Common(first);
        Assert.Contains("MY FOCUS", first);
        Assert.Contains(frame, first);
        Assert.DoesNotContain("## Previous round", first);
        Assert.DoesNotContain("First check each earlier must", first);
        const string focusContract = "Finish with your verdict: one JSON object in this form: {\"summary\"";
        if (acceptance) Assert.DoesNotContain(focusContract, first);
        else Assert.Contains(focusContract, first);
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["7:0"], ["7:1"], null);
        var repair = ReviewerPrompt.Build("MY FOCUS", frame, decision, [Earlier()], acceptance);
        Common(repair);
        Repair(repair);
        Assert.Contains("Sent back to the implementer:", repair);
        Assert.Contains("7:0: First blocker (a.cs:1)", repair);
        Assert.Contains("Dismissed by the developer", repair);
        Assert.Contains("7:1: Second blocker (b.cs:2)", repair);
        Assert.True(repair.IndexOf("Sent back to the implementer:", StringComparison.Ordinal) < repair.IndexOf("7:0: First blocker (a.cs:1)", StringComparison.Ordinal));
        Assert.True(repair.IndexOf("7:0: First blocker (a.cs:1)", StringComparison.Ordinal) < repair.IndexOf("Dismissed by the developer", StringComparison.Ordinal));
        Assert.True(repair.IndexOf("Dismissed by the developer", StringComparison.Ordinal) < repair.IndexOf("7:1: Second blocker (b.cs:2)", StringComparison.Ordinal));
        Assert.Contains("MY FOCUS", repair);
        Assert.Contains(frame, repair);
        if (acceptance) Assert.DoesNotContain(focusContract, repair);
        else Assert.Contains(focusContract, repair);
    }
}
