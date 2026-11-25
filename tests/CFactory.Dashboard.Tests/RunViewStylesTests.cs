using System.Text.RegularExpressions;

namespace CFactory.Dashboard.Tests;

public class RunViewStylesTests
{
    private static string Css() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "app.css"));

    private static string Body(string css, string selector)
    {
        var m = Regex.Match(css, Regex.Escape(selector) + @"\s*\{([^}]*)\}");
        Assert.True(m.Success, $"Rule '{selector}' not found");
        return m.Groups[1].Value;
    }

    [Fact]
    public void RunViewSectionsOtherThanOutputDoNotShrink()
    {
        var body = Body(Css(), ".run-view > :not(.output-section)");
        Assert.Matches(@"flex-shrink:\s*0", body);
    }

    [Fact]
    public void OutputSectionKeepsFillAndMinHeight()
    {
        var css = Css();
        var body = Body(css, ".output-section");
        Assert.Matches(@"flex:\s*1\s*;", body);
        Assert.Matches(@"min-height:\s*16rem", body);
        Assert.Matches(@"min-height:\s*100%", Body(css, ".run-view"));
    }

    [Fact]
    public void NotMetEvidenceRowsHaveAStyle()
    {
        Assert.False(string.IsNullOrWhiteSpace(Body(Css(), ".evidence-not-met")));
    }

    [Fact]
    public void NarrowLayoutOverridesRemain()
    {
        var css = Css();
        Assert.Matches(@"\.output-section\s*\{\s*flex:\s*none;\s*height:\s*70vh;", css);
    }
}
