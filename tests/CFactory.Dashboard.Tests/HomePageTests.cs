using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class HomePageTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FactoryStateStore _store = new();

    public HomePageTests()
    {
        Services.AddSingleton(_store);
        Services.AddSingleton<IRunDetailSource>(_store);
    }

    private static RunDto Run(long id, string state, string source = "text", string? model = null,
        DateTimeOffset? started = null, DateTimeOffset? finished = null, int input = 0, int output = 0) =>
        new(id, source, $"title {id}", state, null, "sha", T0, started, finished, model, input, output);

    private static string Rows(IRenderedComponent<Home> cut, string section) =>
        string.Join("|", cut.FindAll($"section[data-section=\"{section}\"] tbody tr").Select(r => r.TextContent));

    [Fact]
    public void Home_shows_not_connected_banner_when_disconnected()
    {
        var cut = Render<Home>();

        Assert.Contains("Factory not connected", cut.Markup);
        Assert.DoesNotContain("Factory connected", cut.Markup);
    }

    [Fact]
    public void Home_shows_connected_banner_and_machine_name()
    {
        _store.SetConnected("c1", new FactoryStateDto("DEVBOX", []));

        var cut = Render<Home>();

        Assert.Contains("Factory connected", cut.Markup);
        Assert.Contains("DEVBOX", cut.Find("h1").TextContent);
    }

    [Fact]
    public void Home_lists_runs_under_correct_headings()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [
            Run(2, "Running", "pbi:12345", "haiku", started: T0),
            Run(3, "Queued", "pbi:12377"),
            Run(1, "Succeeded", "text", "haiku", T0, T0.AddSeconds(8), 1000, 204),
        ]));

        var cut = Render<Home>();

        var active = Rows(cut, "active");
        Assert.Contains("title 2", active);
        Assert.Contains("PBI 12345", active);
        Assert.Contains("haiku", active);
        Assert.Contains("Running", active);
        Assert.DoesNotContain("title 3", active);

        var queue = Rows(cut, "queue");
        Assert.Contains("title 3", queue);
        Assert.Contains("PBI 12377", queue);
        Assert.Contains("—", queue); // no model yet
        Assert.Contains("Queued", queue);

        var finished = Rows(cut, "finished");
        Assert.Contains("title 1", finished);
        Assert.Contains("text", finished);
        Assert.Contains("Succeeded", finished);
        Assert.Contains("0:08", finished);
        Assert.Contains("1 204 tokens", finished);

        Assert.Equal(["Active runs", "Queue", "Finished"], cut.FindAll("section h2").Select(h => h.TextContent));
    }

    [Fact]
    public void Home_rows_link_to_the_detail_page()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [Run(5, "Queued")]));

        var cut = Render<Home>();

        Assert.Contains(cut.FindAll("tbody a"), a => a.GetAttribute("href") == "/runs/5");
    }

    [Fact]
    public void Home_shows_empty_text_per_section()
    {
        var cut = Render<Home>();

        Assert.Contains("No active runs", cut.Markup);
        Assert.Contains("Queue is empty", cut.Markup);
        Assert.Contains("Nothing finished yet", cut.Markup);
    }

    [Fact]
    public void Home_updates_when_store_changes()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [Run(3, "Queued")]));
        var cut = Render<Home>();
        Assert.Contains("title 3", Rows(cut, "queue"));
        Assert.Equal("", Rows(cut, "active"));

        _store.Apply(Run(3, "Running", model: "haiku", started: T0));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("", Rows(cut, "queue"));
            Assert.Contains("title 3", Rows(cut, "active"));
        });
    }

    [Fact]
    public void Home_flips_banner_when_factory_disconnects()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", []));
        var cut = Render<Home>();
        Assert.Contains("Factory connected", cut.Markup);

        _store.SetDisconnected("c1");

        cut.WaitForAssertion(() => Assert.Contains("Factory not connected", cut.Markup));
    }

    [Fact]
    public void Home_state_is_shown_as_text_with_a_state_class()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [Run(1, "Failed", started: T0, finished: T0)]));

        var cut = Render<Home>();

        var state = cut.Find("tbody .state");
        Assert.Equal("Failed", state.TextContent.Trim());
        Assert.Contains("state-failed", state.ClassList);
    }

    [Fact]
    public void Home_survives_store_changes_after_it_is_disposed()
    {
        var cut = Render<Home>();
        cut.Dispose();

        _store.Apply(Run(1, "Queued"));
    }
}
