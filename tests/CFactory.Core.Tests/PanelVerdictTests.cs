namespace CFactory.Core.Tests;

public class PanelVerdictTests
{
    [Fact]
    public void PanelVerdict_passes_with_only_should_findings()
    {
        var v = PanelVerdict.Parse("""
            {"summary":"ok","findings":[{"severity":"should","problem":"p","fix":"f"}]}
            """, []);
        Assert.NotNull(v);
        Assert.True(v.Passed);
        Assert.Single(v.Findings);
    }

    [Fact]
    public void PanelVerdict_fails_on_a_must_finding_even_when_agent_says_approved()
    {
        var v = PanelVerdict.Parse("""
            {"approved":true,"summary":"ok","findings":[{"severity":"must","problem":"p","fix":"f"}]}
            """, []);
        Assert.NotNull(v);
        Assert.False(v.Passed);
    }

    [Fact]
    public void PanelVerdict_unreadable_returns_null()
    {
        Assert.Null(PanelVerdict.Parse("no json here", []));
        Assert.Null(PanelVerdict.Parse(null, []));
        Assert.Null(PanelVerdict.Parse("""{"summary":"x"}""", []));
    }
}
