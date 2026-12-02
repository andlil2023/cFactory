using AngleSharp.Dom;
using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class RunSidebarTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FactoryStateStore _store = new();

    public RunSidebarTests() => Services.AddSingleton(_store);

    private static RunDto Run(long id, string state, string source = "text", string? model = null,
        DateTimeOffset? started = null, DateTimeOffset? finished = null, int input = 0, int output = 0) =>
        new(id, source, $"title {id}", state, null, "sha", T0, started, finished, model, input, output);

    private void Seed(params RunDto[] runs) => _store.SetConnected("c1", new FactoryStateDto("BOX", runs));

    private static IElement Group(IRenderedComponent<RunSidebar> cut, string name) =>
        cut.Find($".group[data-group=\"{name}\"]");

    [Fact]
    public void Sidebar_groups_are_in_order_queue_active_finished()
    {
        var cut = Render<RunSidebar>();

        Assert.Equal(["queue", "active", "finished"], cut.FindAll(".group").Select(g => g.GetAttribute("data-group")));
        Assert.Equal(["Queue", "Active runs", "Finished"], cut.FindAll(".group-name").Select(n => n.TextContent));
    }

    [Fact]
    public void Sidebar_lists_runs_in_their_group_with_counts()
    {
        Seed(Run(2, "Running", started: T0), Run(3, "Queued"), Run(4, "Queued"), Run(1, "Succeeded", started: T0, finished: T0));

        var cut = Render<RunSidebar>();

        var queue = Group(cut, "queue");
        Assert.Equal("2", queue.QuerySelector(".count")!.TextContent);
        Assert.Contains("title 3", queue.TextContent);
        Assert.Contains("title 4", queue.TextContent);
        Assert.DoesNotContain("title 2", queue.TextContent);

        var active = Group(cut, "active");
        Assert.Equal("1", active.QuerySelector(".count")!.TextContent);
        Assert.Contains("title 2", active.TextContent);

        var finished = Group(cut, "finished");
        Assert.Equal("1", finished.QuerySelector(".count")!.TextContent);
        Assert.Contains("title 1", finished.TextContent);
    }

    [Fact]
    public void Sidebar_marks_held_runs_without_moving_them_out_of_the_queue()
    {
        Seed(Run(1, "Queued") with { IsHeld = true }, Run(2, "Queued"));
        var cut = Render<RunSidebar>();

        var rows = Group(cut, "queue").QuerySelectorAll(".run-item");
        Assert.Equal(2, rows.Length);
        Assert.Equal("Held", rows[0].QuerySelector(".state-queued:not(.dot)")!.TextContent);
        Assert.Null(rows[1].QuerySelector(".state-queued:not(.dot)"));
    }

    [Fact]
    public void Sidebar_item_shows_the_repository_of_a_run()
    {
        Seed(Run(5, "Queued") with { Repo = "cfactory" }, Run(6, "Queued"));

        var cut = Render<RunSidebar>();

        Assert.Equal("cfactory", cut.Find(".run-repo").TextContent);
        Assert.Single(cut.FindAll(".run-repo"));
    }

    [Fact]
    public void Sidebar_items_link_to_the_run_and_carry_the_full_title()
    {
        Seed(Run(5, "Queued"));

        var cut = Render<RunSidebar>();

        var item = cut.Find(".run-item");
        Assert.Equal("/runs/5", item.GetAttribute("href"));
        Assert.Equal("title 5", item.GetAttribute("title"));
        Assert.Equal("#5", cut.Find(".run-id").TextContent);
    }

    [Fact]
    public void Sidebar_item_shows_a_state_dot()
    {
        Seed(Run(1, "Failed", started: T0, finished: T0));

        var cut = Render<RunSidebar>();

        Assert.Contains("state-failed", cut.Find(".run-item .dot").ClassList);
    }

    [Fact]
    public void Sidebar_item_carries_its_state_as_text()
    {
        Seed(Run(1, "Failed", started: T0, finished: T0));

        var cut = Render<RunSidebar>();

        Assert.Equal("Failed", cut.Find(".run-item .sr-only").TextContent);
        Assert.Equal("Failed", cut.Find(".run-item .dot").GetAttribute("title"));
    }

    [Fact]
    public void Sidebar_shows_empty_note_per_group()
    {
        var cut = Render<RunSidebar>();

        Assert.Contains("Queue is empty", cut.Markup);
        Assert.Contains("No active runs", cut.Markup);
        Assert.Contains("Nothing finished yet", cut.Markup);
        Assert.All(cut.FindAll(".count"), c => Assert.Equal("0", c.TextContent));
    }

    [Fact]
    public void Sidebar_group_collapses_and_expands()
    {
        Seed(Run(3, "Queued"));
        var cut = Render<RunSidebar>();

        cut.Find(".group[data-group=\"queue\"] .group-header").Click();

        Assert.Equal("false", Group(cut, "queue").QuerySelector(".group-header")!.GetAttribute("aria-expanded"));
        Assert.Empty(Group(cut, "queue").QuerySelectorAll(".run-item"));
        Assert.Equal("1", Group(cut, "queue").QuerySelector(".count")!.TextContent);

        cut.Find(".group[data-group=\"queue\"] .group-header").Click();

        Assert.Equal("true", Group(cut, "queue").QuerySelector(".group-header")!.GetAttribute("aria-expanded"));
        Assert.Single(Group(cut, "queue").QuerySelectorAll(".run-item"));
    }

    [Fact]
    public void Sidebar_highlights_the_current_run()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/3");
        Seed(Run(3, "Queued"), Run(4, "Queued"));

        var cut = Render<RunSidebar>();

        Assert.Contains("active", cut.Find(".run-item[href=\"/runs/3\"]").ClassList);
        Assert.DoesNotContain("active", cut.Find(".run-item[href=\"/runs/4\"]").ClassList);
    }

    [Fact]
    public void Sidebar_highlight_follows_a_run_into_its_new_group()
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo("/runs/3");
        Seed(Run(3, "Queued"));
        var cut = Render<RunSidebar>();

        _store.Apply(Run(3, "Running", started: T0));

        cut.WaitForAssertion(() =>
        {
            Assert.Single(Group(cut, "active").QuerySelectorAll(".run-item.active[href=\"/runs/3\"]"));
            Assert.Empty(Group(cut, "queue").QuerySelectorAll(".run-item"));
        });
    }

    [Fact]
    public void Sidebar_keeps_runs_when_the_factory_disconnects()
    {
        Seed(Run(3, "Queued"));
        var cut = Render<RunSidebar>();

        _store.SetDisconnected("c1");

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".run-item")));
    }

    [Fact]
    public void Sidebar_shows_duration_for_a_finished_run()
    {
        Seed(Run(1, "Succeeded", started: T0, finished: T0.AddSeconds(8)));

        var cut = Render<RunSidebar>();

        Assert.Equal("0:08", cut.Find(".run-time").TextContent);
    }

    [Fact]
    public void A_needs_clarification_run_has_its_own_badge()
    {
        Seed(Run(1, "NeedsClarification", started: T0, finished: T0));

        var sidebar = Render<RunSidebar>();
        Assert.Contains("state-needs-clarification", sidebar.Find(".run-item .dot").ClassList);
        Assert.Equal("Needs clarification", sidebar.Find(".run-item .sr-only").TextContent);

        var badge = Render<StateBadge>(p => p.Add(c => c.State, "NeedsClarification"));
        Assert.Equal("Needs clarification", badge.Find(".state").TextContent);
        Assert.Contains("state-needs-clarification", badge.Find(".state").ClassList);
        Assert.Equal("Failed", Render<StateBadge>(p => p.Add(c => c.State, "Failed")).Find(".state").TextContent);
    }

    [Fact]
    public void Sidebar_survives_store_changes_after_it_is_disposed()
    {
        var cut = Render<RunSidebar>();
        cut.Dispose();

        _store.Apply(Run(1, "Queued"));
    }
}
