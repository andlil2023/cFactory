namespace CFactory.Core.Tests;

public class ReviewerPromptTests
{
    [Fact]
    public void Round_one_prompt_has_focus_then_frame_and_no_previous_round()
    {
        var prompt = ReviewerPrompt.Build("FOCUS TEXT", "FRAME TEXT", null, []);
        Assert.StartsWith("## Your focus", prompt);
        Assert.True(prompt.IndexOf("FOCUS TEXT", StringComparison.Ordinal) < prompt.IndexOf("FRAME TEXT", StringComparison.Ordinal));
        Assert.DoesNotContain("## Previous round", prompt);
        Assert.Contains("\"findings\"", prompt);
    }

    [Fact]
    public void Round_two_prompt_identifies_findings_under_their_decision_headings()
    {
        var review = new Review(1, 5, false, "s", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "Same problem", null),
             new ReviewFinding(RuleSeverity.Must, null, "b.cs", 2, "Same problem", null)]) { Id = 7, Reviewer = "code-quality", Round = 1 };
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["7:0"], ["7:1"], null);
        var prompt = ReviewerPrompt.Build("F", "FRAME", decision, [review]);
        var nl = Environment.NewLine;
        var section = prompt.Split(nl + nl).Single(s => s.StartsWith("## Previous round", StringComparison.Ordinal));
        Assert.Equal(string.Join(nl,
            "## Previous round",
            "Account for each sent-back blocker in your summary. Focus on repairs, without waiving unmet acceptance criteria. For a newly discovered blocker give a concrete failure or missing required evidence; do not demand a stronger test for behavior already proved.",
            "Sent back to the implementer:",
            "- 7:0: Same problem (a.cs:1)",
            "Dismissed by the developer (do not raise again unless the fix made them worse):",
            "- 7:1: Same problem (b.cs:2)"), section);
    }

    [Fact]
    public void Round_two_preserves_unresolved_references_and_optional_locations()
    {
        var review = new Review(1, 5, false, "s", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", null, "File only", null),
             new ReviewFinding(RuleSeverity.Should, null, null, 3, "Line only", null),
             new ReviewFinding(RuleSeverity.Should, null, null, null, "No location", null)]) { Id = 7 };
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["7:0", "7:1", "7:2", "7:9", "unknown"], [], null);
        var prompt = ReviewerPrompt.Build("F", "FRAME", decision, [review]);
        var nl = Environment.NewLine;
        var section = prompt.Split(nl + nl).Single(s => s.StartsWith("## Previous round", StringComparison.Ordinal));
        Assert.Equal(string.Join(nl,
            "## Previous round",
            "Account for each sent-back blocker in your summary. Focus on repairs, without waiving unmet acceptance criteria. For a newly discovered blocker give a concrete failure or missing required evidence; do not demand a stronger test for behavior already proved.",
            "Sent back to the implementer:",
            "- 7:0: File only (a.cs)",
            "- 7:1: Line only (line 3)",
            "- 7:2: No location",
            "- 7:9",
            "- unknown"), section);
    }
}
