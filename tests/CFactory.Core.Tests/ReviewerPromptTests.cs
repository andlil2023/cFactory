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
    public void Round_two_prompt_lists_sent_back_and_dismissed_items_by_text()
    {
        var review = new Review(1, 5, false, "s", [],
            [new ReviewFinding(RuleSeverity.Must, null, "a.cs", 1, "Null deref", null),
             new ReviewFinding(RuleSeverity.Must, null, "b.cs", 2, "Bad name", null)]) { Id = 7, Reviewer = "code-quality", Round = 1 };
        var decision = new ReviewDecision(1, ReviewAction.SendBack, ["7:0"], ["7:1"], null);
        var prompt = ReviewerPrompt.Build("F", "FRAME", decision, [review]);
        Assert.Contains("## Previous round", prompt);
        Assert.Contains("Sent back to the implementer:", prompt);
        Assert.Contains("- Null deref", prompt);
        Assert.Contains("Dismissed by the developer (do not raise again unless the fix made them worse):", prompt);
        Assert.Contains("- Bad name", prompt);
    }
}
