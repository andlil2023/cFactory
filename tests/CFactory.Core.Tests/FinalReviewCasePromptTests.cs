namespace CFactory.Core.Tests;

public class FinalReviewCasePromptTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Both_panel_roles_request_case_metadata(bool acceptance)
    {
        var prompt = ReviewerPrompt.Build("focus", "frame", null, [], acceptance);
        Assert.Contains("Decision rule:", prompt);
        Assert.Contains("Case:", prompt);
        Assert.Contains("Expected:", prompt);
        Assert.Contains("Proof:", prompt);
        Assert.Contains("separate finding or unmet criterion", prompt);
        Assert.Contains("Include each evidenced neighboring input", prompt);
        Assert.Contains("repeating Case, Expected and Proof lines", prompt);
        Assert.Contains("each input with its own outcome and proof within the same item", prompt);
        Assert.Contains("only cases and proof supported by evidence", prompt);
        Assert.Contains(string.Join(Environment.NewLine, "Decision rule: <behavioral decision>",
            "Case: <distinguishing input>", "Expected: <outcome>",
            "Proof: Proof target: <test or concrete observation target>; Proof boundary: <when or where observed>; <test assertion or concrete observation>"), prompt);
        Assert.Contains("Do not guess missing anchors", prompt);
    }
}
