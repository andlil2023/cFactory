namespace CFactory.Core.Tests;

public class ReviewerFocusTests
{
    [Fact]
    public void Each_built_in_reviewer_has_a_default_focus()
    {
        foreach (var name in Reviewers.BuiltIn)
        {
            var text = ReviewerFocus.Load(new ReviewerConfig { Name = name }, "unused");
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.True(text.Split('\n').Length <= 25);
        }
        Assert.Contains("UI code only", ReviewerFocus.Load(new ReviewerConfig { Name = "ui" }, "unused"));
    }

    [Fact]
    public void Prompt_file_overrides_built_in()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "mine.md"), "My focus.");
            var text = ReviewerFocus.Load(new ReviewerConfig { Name = "code-quality", PromptFile = "mine.md" }, dir);
            Assert.Equal("My focus.", text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Missing_prompt_file_throws_naming_reviewer()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            ReviewerFocus.Load(new ReviewerConfig { Name = "security", PromptFile = "none.md" }, Path.GetTempPath()));
        Assert.Contains("Reviewer 'security'", ex.Message);
    }
}
