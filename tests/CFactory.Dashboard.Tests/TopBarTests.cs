using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class TopBarTests : BunitContext
{
    private readonly FactoryStateStore _store = new();

    public TopBarTests() => Services.AddSingleton(_store);

    [Fact]
    public void TopBar_shows_not_connected_when_disconnected()
    {
        var cut = Render<TopBar>();

        Assert.Contains("Factory not connected", cut.Markup);
        Assert.DoesNotContain("Factory connected", cut.Markup);
        Assert.Empty(cut.FindAll(".machine"));
    }

    [Fact]
    public void TopBar_shows_connected_and_machine_name()
    {
        _store.SetConnected("c1", new FactoryStateDto("DEVBOX", []));

        var cut = Render<TopBar>();

        Assert.Contains("Factory connected", cut.Markup);
        Assert.Contains("DEVBOX", cut.Find(".machine").TextContent);
    }

    [Fact]
    public void TopBar_flips_when_factory_disconnects()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", []));
        var cut = Render<TopBar>();
        Assert.Contains("Factory connected", cut.Markup);

        _store.SetDisconnected("c1");

        cut.WaitForAssertion(() => Assert.Contains("Factory not connected", cut.Markup));
    }

    [Fact]
    public void TopBar_brand_links_home()
    {
        var cut = Render<TopBar>();

        Assert.Equal("/", cut.Find("a.brand").GetAttribute("href"));
    }

    [Fact]
    public void TopBar_survives_store_changes_after_it_is_disposed()
    {
        var cut = Render<TopBar>();
        cut.Dispose();

        _store.SetConnected("c1", new FactoryStateDto("BOX", []));
    }
}
