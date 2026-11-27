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

    private static string Tile(IRenderedComponent<Home> cut, string tile) =>
        cut.Find($"[data-tile={tile}] .tile-value").TextContent;

    [Fact]
    public void A_running_run_with_several_tasks_shows_its_progress()
    {
        IReadOnlyList<RunDto> runs = [Run(2, "Running", started: T0) with { TaskCount = 3, TasksDone = 2 }];

        var cut = Render<Components.RunTable>(p => p.Add(c => c.Runs, runs));

        Assert.Equal("2/3", cut.Find(".run-progress").TextContent.Trim());
        Assert.Equal("2/3", RunFormat.Progress(runs[0]));
    }

    [Fact]
    public void A_blocked_run_shows_the_badge_and_its_dependency_names()
    {
        IReadOnlyList<RunDto> runs = [Run(2, "Blocked", started: T0) with { BlockedOn = ["serverAPI", "other"] }];

        var cut = Render<Components.RunTable>(p => p.Add(c => c.Runs, runs));

        Assert.Equal("Blocked", cut.Find(".state").TextContent);
        Assert.True(cut.Find(".state").ClassList.Contains("state-blocked"));
        Assert.Equal("waits for serverAPI, other", cut.Find(".run-waits").TextContent.Trim());
    }

    [Fact]
    public void Other_runs_show_none()
    {
        IReadOnlyList<RunDto> runs = [
            Run(2, "Running", started: T0) with { TaskCount = 1, TasksDone = 0 },
            Run(3, "Queued") with { TaskCount = 3, TasksDone = 1 },
            Run(1, "Succeeded", started: T0, finished: T0) with { TaskCount = 3, TasksDone = 3 },
        ];

        var cut = Render<Components.RunTable>(p => p.Add(c => c.Runs, runs));

        Assert.Empty(cut.FindAll(".run-progress"));
        Assert.All(runs, r => Assert.Equal("", RunFormat.Progress(r)));
    }

    [Fact]
    public void Home_tiles_show_counts()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [
            Run(2, "Running", started: T0),
            Run(3, "Queued"),
            Run(4, "Queued"),
            Run(1, "Succeeded", started: T0, finished: T0),
        ]));

        var cut = Render<Home>();

        Assert.Equal("2", Tile(cut, "queued"));
        Assert.Equal("1", Tile(cut, "active"));
        Assert.Equal("1", Tile(cut, "finished"));
    }

    [Fact]
    public void Home_lists_recent_finished_runs()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [
            Run(1, "Succeeded", "text", "haiku", T0, T0.AddSeconds(8), 1000, 204),
            Run(3, "Queued"),
        ]));

        var cut = Render<Home>();

        var recent = Rows(cut, "recent");
        Assert.Contains("title 1", recent);
        Assert.Contains("Succeeded", recent);
        Assert.Contains("0:08", recent);
        Assert.Contains("1 204 tokens", recent);
        Assert.DoesNotContain("title 3", recent);
    }

    [Fact]
    public void Home_shows_at_most_20_recent_runs()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX",
            [.. Enumerable.Range(1, 25).Select(i => Run(i, "Succeeded", started: T0, finished: T0))]));

        var cut = Render<Home>();

        Assert.Equal(20, cut.FindAll("section[data-section=\"recent\"] tbody tr").Count);
    }

    [Fact]
    public void Home_rows_link_to_the_detail_page()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [Run(5, "Succeeded", started: T0, finished: T0)]));

        var cut = Render<Home>();

        Assert.Contains(cut.FindAll("tbody a"), a => a.GetAttribute("href") == "/runs/5");
    }

    [Fact]
    public void Home_shows_empty_text_when_nothing_finished()
    {
        var cut = Render<Home>();

        Assert.Contains("Nothing finished yet", cut.Markup);
    }

    [Fact]
    public void Home_updates_when_store_changes()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [Run(3, "Queued")]));
        var cut = Render<Home>();
        Assert.Equal("1", Tile(cut, "queued"));

        _store.Apply(Run(3, "Running", model: "haiku", started: T0));

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("0", Tile(cut, "queued"));
            Assert.Equal("1", Tile(cut, "active"));
        });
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
