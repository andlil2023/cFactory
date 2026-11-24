using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class RunDetailPageTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FactoryStateStore _store = new();
    private readonly FakeDetailSource _source = new();

    public RunDetailPageTests()
    {
        JSInterop.Mode = JSRuntimeMode.Loose;
        Services.AddSingleton(_store);
        Services.AddSingleton<IRunDetailSource>(_source);
    }

    private static RunDto Run(long id, string state = "Running", string? failure = null, string sha = "0123456789abcdef0123") =>
        new(id, "pbi:42", $"title {id}", state, failure, sha, T0, T0, null, "haiku", 1000, 204);

    private static OutputEventDto Out(int seq, string text, string kind = "assistant", long exec = 1) =>
        new(exec, seq, T0.AddSeconds(seq), kind, text);

    private static RunDetailDto Detail(RunDto run, string snapshot = "snapshot", params OutputEventDto[] output) =>
        new(run, snapshot, [], output);

    private IRenderedComponent<RunDetail> RenderDetail(long id) => Render<RunDetail>(p => p.Add(c => c.Id, id));

    private static string[] Lines(IRenderedComponent<RunDetail> cut) =>
        [.. cut.FindAll(".output-log .line .text").Select(e => e.TextContent)];

    [Fact]
    public void Detail_shows_header_fields()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.Contains("title 7", cut.Markup);
        Assert.Contains("PBI 42", cut.Markup);
        Assert.Contains("Running", cut.Markup);
        Assert.Contains("0123456789ab", cut.Markup);
        Assert.DoesNotContain("0123456789abc", cut.Markup);
        Assert.Contains("haiku", cut.Markup);
        Assert.Contains("1 204 tokens", cut.Markup);
    }

    [Fact]
    public void Detail_shows_failure_reason()
    {
        var run = Run(7, "Failed", failure: "agent exploded");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.Contains("agent exploded", cut.Markup);
    }

    [Fact]
    public void Detail_shows_loaded_output_in_order()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "second"));

        var cut = RenderDetail(7);

        Assert.Equal(["first", "second"], Lines(cut));
    }

    [Fact]
    public void Detail_appends_live_output()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        _store.Append(7, Out(1, "live line"));
        _store.Append(8, Out(0, "other run"));

        cut.WaitForAssertion(() => Assert.Equal(["first", "live line"], Lines(cut)));
    }

    [Fact]
    public void Detail_ignores_output_already_shown()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "second"));
        var cut = RenderDetail(7);

        _store.Append(7, Out(1, "second"));
        _store.Append(7, Out(2, "third"));

        cut.WaitForAssertion(() => Assert.Equal(["first", "second", "third"], Lines(cut)));
    }

    [Fact]
    public void Detail_error_output_is_labelled_and_marked()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "boom", "error"), Out(1, "note", "system"));

        var cut = RenderDetail(7);

        var error = cut.Find(".line-error");
        Assert.Contains("error", error.QuerySelector(".kind")!.TextContent);
        Assert.Contains("boom", error.TextContent);
        Assert.NotEmpty(cut.FindAll(".line-system"));
    }

    [Fact]
    public void Detail_unknown_run_shows_not_found()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", []));

        var cut = RenderDetail(99);

        Assert.Contains("Run not found.", cut.Markup);
    }

    [Fact]
    public void Detail_snapshot_is_html_encoded()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "<script>alert(1)</script>");

        var cut = RenderDetail(7);

        Assert.Contains("&lt;script&gt;", cut.Markup);
        Assert.DoesNotContain("<script>alert", cut.Markup);
        Assert.Contains("PBI snapshot", cut.Find("details summary").TextContent);
    }

    [Fact]
    public void Detail_while_disconnected_shows_header_from_store_and_a_note()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _store.SetDisconnected("c1");

        var cut = RenderDetail(7);

        Assert.Contains("title 7", cut.Markup);
        Assert.Contains("Detail unavailable while the factory is not connected.", cut.Markup);
        Assert.DoesNotContain("Run not found.", cut.Markup);
    }

    [Fact]
    public void Detail_loads_automatically_once_the_factory_connects()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _store.SetDisconnected("c1");
        var cut = RenderDetail(7);
        Assert.Contains("Detail unavailable", cut.Markup);

        _source.Detail = Detail(run, "the snapshot", Out(0, "now visible"));
        _store.SetConnected("c2", new FactoryStateDto("BOX", [run]));

        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("Detail unavailable", cut.Markup);
            Assert.Contains("now visible", cut.Markup);
            Assert.Contains("the snapshot", cut.Markup);
        });
    }

    [Fact]
    public void Detail_header_follows_store_changes()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);
        var cut = RenderDetail(7);

        _store.Apply(Run(7, "Failed", failure: "it broke"));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("it broke", cut.Markup);
            Assert.Equal("Failed", cut.Find("header .state").TextContent.Trim());
        });
    }

    private sealed class FakeDetailSource : IRunDetailSource
    {
        public RunDetailDto? Detail { get; set; }

        public Task<RunDetailDto?> GetRunDetailAsync(long runId) =>
            Task.FromResult(Detail is not null && Detail.Run.Id == runId ? Detail : null);
    }
}
