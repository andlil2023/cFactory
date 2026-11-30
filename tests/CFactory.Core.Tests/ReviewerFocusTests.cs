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
    public void Security_is_a_built_in_with_security_specific_instructions()
    {
        Assert.Equal(new[] { "acceptance", "code-quality", "test-coverage", "edge-cases", "ui", "security" }, Reviewers.BuiltIn);
        var text = ReviewerFocus.Load(new ReviewerConfig { Name = "security" }, "unused");
        foreach (var phrase in new[]
        {
            "authentication", "authorization", "secrets and credentials", "command, SQL and path injection",
            "unsafe deserialization", "sensitive data in logs or output", "process execution and its arguments",
            "file system access outside intended folders", "dependencies", "trust boundaries",
            "Inspect related code rather than trusting the implementer.",
            "Require concrete evidence and the affected location for a Must finding; avoid generic security advice.",
            "When the change has no security-relevant part, say so in the summary and report no Must finding.",
            "Hardening against threats not stated in the PBI is a Should finding."
        })
            Assert.Contains(phrase, text);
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
    public void Security_prompt_file_is_used_only_when_explicitly_selected()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var defaultFocus = ReviewerFocus.Load(new ReviewerConfig { Name = "security" }, "unused");
            const string customFocus = "Distinctive security focus.\nSecond line.";
            File.WriteAllText(Path.Combine(dir, "security.md"), customFocus);

            var overridden = ReviewerFocus.Load(new ReviewerConfig { Name = "security", PromptFile = "security.md" }, dir);
            var withoutPromptFile = ReviewerFocus.Load(new ReviewerConfig { Name = "security" }, dir);

            Assert.Equal(customFocus, overridden);
            Assert.NotEqual(customFocus, defaultFocus);
            Assert.Equal(defaultFocus, withoutPromptFile);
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
