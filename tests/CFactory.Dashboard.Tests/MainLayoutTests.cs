using Bunit;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Layout;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class MainLayoutTests : BunitContext
{
    public MainLayoutTests() => Services.AddSingleton(new FactoryStateStore());

    [Fact]
    public void Layout_renders_top_bar_sidebar_and_body()
    {
        var cut = Render<MainLayout>(p => p.Add(l => l.Body, (RenderFragment)(b => b.AddMarkupContent(0, "<p id=\"marker\">body</p>"))));

        Assert.NotNull(cut.Find("header.topbar"));
        Assert.NotNull(cut.Find("nav.sidebar"));
        Assert.NotNull(cut.Find("main.main"));
        Assert.NotNull(cut.Find("main.main #marker"));
        Assert.Contains("Factory not connected", cut.Markup);
    }
}
