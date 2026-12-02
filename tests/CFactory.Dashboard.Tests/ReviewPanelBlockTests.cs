using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Dashboard.Tests;

public class ReviewPanelBlockTests : BunitContext
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly FakeActions _actions = new();

    public ReviewPanelBlockTests() => Services.AddSingleton<IRunActionSource>(_actions);

    private static ReviewerResultDto Result(string name, int round, string status, params ReviewerFindingDto[] findings) =>
        new(name, "sonnet", round, status, "summary", 1, findings, []);

    private static ReviewerFindingDto Must(string reference, string problem) =>
        new(reference, "must", "src/Foo.cs", 42, problem, "do it", "");

    private static EvidenceDto Evidence(int max = 3, int round = 2)
    {
        var reviewers = new List<ReviewerResultDto>
        {
            Result("acceptance", 1, "pass"),
            Result("test-coverage", 1, "fail", Must("5:0", "old problem")),
            Result("acceptance", round, "pass"),
            Result("test-coverage", round, "fail", Must("12:0", "No test for empty input"), Must("12:1", "Error path untested")),
            Result("edge-cases", round, "error") with { ErrorRef = "13:error" },
        };
        return new EvidenceDto([], [], reviewers, [new ReviewDecisionDto(1, "send-back", ["5:0"], [], null, T0)], max);
    }

    private IRenderedComponent<ReviewPanelBlock> Render(EvidenceDto evidence, string state = "ReviewFailed") =>
        Render<ReviewPanelBlock>(p => p.Add(c => c.Evidence, evidence).Add(c => c.RunId, 7L).Add(c => c.State, state));

    [Fact]
    public void Shows_a_pass_fail_or_error_badge_per_reviewer_of_the_latest_round()
    {
        var cut = Render(Evidence());

        var badges = cut.FindAll(".review-panel > .panel-reviewer .reviewer-badge").Select(b => b.TextContent.Trim()).ToArray();
        Assert.Equal(["pass", "fail", "error"], badges);
        Assert.Contains("round 2 of 3", cut.Find("h2").TextContent);
        Assert.Empty(cut.FindAll(".panel-routing-reason, .badge-skipped, .badge-selected"));
    }

    [Fact]
    public void Routing_reasons_stay_in_their_round_and_do_not_replace_verdicts_or_findings()
    {
        const string oldReason = "No change under ‘ui/’, including a <preview>.xaml.";
        var evidence = new EvidenceDto([], [],
            [Result("UI", 2, "fail", Must("12:0", "Broken layout"))])
        {
            RoutingRounds =
            [
                new(1, [new("ui", false, oldReason)]),
                new(2, [new("ui", true, "Changed ui/App.xaml"),
                        new("security", false, "No matching security paths"),
                        new("acceptance", true, "Criteria present")])
            ]
        };
        var cut = Render(evidence);

        var history = cut.Find("details.earlier-round");
        Assert.Contains("Round 1", history.QuerySelector("summary")!.TextContent);
        Assert.Equal(oldReason, history.QuerySelector(".panel-routing-reason")!.TextContent);
        Assert.Equal("Not run (skipped)", history.QuerySelector(".badge-skipped")!.TextContent);
        Assert.Null(history.QuerySelector("preview"));

        var verdict = cut.Find(".review-panel > details.panel-reviewer");
        Assert.Equal("fail", verdict.QuerySelector(".badge-fail")!.TextContent);
        Assert.Equal("Selected: Changed ui/App.xaml", verdict.QuerySelector(".panel-routing-reason")!.TextContent);
        Assert.Equal("summary", verdict.QuerySelector(".panel-summary")!.TextContent);
        Assert.Equal("Broken layout", verdict.QuerySelector(".panel-problem")!.TextContent);

        var routingOnly = cut.FindAll(".review-panel > .panel-routing-only");
        Assert.Collection(routingOnly, skip =>
        {
            Assert.Equal("Not run (skipped)", skip.QuerySelector(".badge-skipped")!.TextContent);
            Assert.Equal("security", skip.QuerySelector(".reviewer-name")!.TextContent);
            Assert.Equal("No matching security paths", skip.QuerySelector(".panel-routing-reason")!.TextContent);
        }, pending =>
        {
            Assert.Equal("Selected", pending.QuerySelector(".badge-selected")!.TextContent);
            Assert.Equal("acceptance", pending.QuerySelector(".reviewer-name")!.TextContent);
            Assert.Equal("Criteria present", pending.QuerySelector(".panel-routing-reason")!.TextContent);
        });
        Assert.Single(cut.FindAll(".panel-check"));
        Assert.Single(cut.FindAll(".panel-item"));
    }

    [Fact]
    public void Send_back_uses_only_blocking_refs_from_the_current_round()
    {
        var first = Evidence();
        var cut = Render(first);
        cut.FindAll(".review-panel > .panel-reviewer .panel-check")[0].Change(true);
        var latest = first with
        {
            MaxReviewRounds = 4,
            Reviewers = [.. first.Reviewers, Result("ui", 3, "fail", Must("21:0", "Broken layout"))],
            RoutingRounds = [new(3, [new("ui", true, "Changed App.xaml"), new("security", false, "No matching paths")])]
        };
        cut.Render(p => p.Add(c => c.Evidence, latest));
        Assert.True(cut.Find(".panel-send-selected").HasAttribute("disabled"));

        cut.Find(".panel-check").Change(true);
        cut.Find(".panel-send-selected").Click();
        Assert.Equal(["21:0"], Assert.Single(_actions.Fixes).Request.Findings);
    }

    [Fact]
    public void Finding_history_is_independent_of_severity_decision_and_selection()
    {
        var evidence = new EvidenceDto([], [],
        [Result("reviewer", 2, "fail",
            Must("12:0", "first") with { History = "new", Decision = "dismissed" },
            Must("12:1", "second") with { History = "repeat", Decision = "sent-back" },
            new ReviewerFindingDto("12:2", "should", "c.cs", null, "legacy", null, ""),
            new ReviewerFindingDto("12:3", "should", "d.cs", null, "advice", null, "") with { History = "new" })], [], 3);
        var cut = Render(evidence);
        var rows = cut.FindAll(".panel-item");
        Assert.Equal(4, rows.Count);
        Assert.Equal("Must", rows[0].QuerySelector(".panel-severity")!.TextContent);
        Assert.Equal("new", rows[0].QuerySelector(".finding-history")!.TextContent);
        Assert.Equal("dismissed", rows[0].QuerySelector(".panel-decision")!.TextContent);
        Assert.Equal("Must", rows[1].QuerySelector(".panel-severity")!.TextContent);
        Assert.Equal("repeat", rows[1].QuerySelector(".finding-history")!.TextContent);
        Assert.Equal("sent back", rows[1].QuerySelector(".panel-decision")!.TextContent);
        Assert.Null(rows[2].QuerySelector(".finding-history"));
        Assert.Null(rows[2].QuerySelector(".panel-check"));
        Assert.Equal("Should", rows[3].QuerySelector(".panel-severity")!.TextContent);
        Assert.Equal("new", rows[3].QuerySelector(".finding-history")!.TextContent);
        Assert.Null(rows[3].QuerySelector(".panel-check"));
        rows[1].QuerySelector(".panel-check")!.Change(true);
        cut.Find(".panel-send-selected").Click();
        Assert.Equal(["12:1"], Assert.Single(_actions.Fixes).Request.Findings);
    }

    [Fact]
    public void Earlier_rounds_are_collapsed()
    {
        var cut = Render(Evidence());

        var earlier = cut.Find("details.earlier-round");
        Assert.False(earlier.HasAttribute("open"));
        Assert.Contains("Round 1", earlier.QuerySelector("summary")!.TextContent);
    }

    [Fact]
    public void Send_back_selected_calls_FixRunAsync_with_the_checked_refs_and_the_note()
    {
        var cut = Render(Evidence());

        cut.FindAll(".review-panel > .panel-reviewer .panel-check")[1].Change(true);
        cut.Find(".panel-note").Input("please fix");
        cut.Find(".panel-send-selected").Click();

        var (id, request) = Assert.Single(_actions.Fixes);
        Assert.Equal(7L, id);
        Assert.Equal(["12:1"], request.Findings);
        Assert.Equal("please fix", request.Note);
        Assert.False(request.All);
    }

    [Fact]
    public void Send_back_all_blocking_and_accept_call_the_actions()
    {
        var cut = Render(Evidence());
        cut.Find(".panel-note").Input("ok");

        cut.Find(".panel-send-all").Click();
        cut.Find(".panel-accept").Click();

        Assert.True(Assert.Single(_actions.Fixes).Request.All);
        Assert.Equal("ok", Assert.Single(_actions.Accepts).Request.Note);
    }

    [Fact]
    public void Send_back_is_disabled_at_the_last_round()
    {
        var cut = Render(Evidence(max: 2, round: 2));

        Assert.True(cut.Find(".panel-send-selected").HasAttribute("disabled"));
        Assert.True(cut.Find(".panel-send-all").HasAttribute("disabled"));
        Assert.False(cut.Find(".panel-accept").HasAttribute("disabled"));
        Assert.Contains("Last round: accept or stop.", cut.Markup);
    }

    [Fact]
    public void No_controls_unless_the_run_is_ReviewFailed()
    {
        var cut = Render(Evidence(), "Succeeded");

        Assert.Empty(cut.FindAll(".panel-controls"));
        Assert.Empty(cut.FindAll(".panel-check"));
    }

    private sealed class FakeActions : IRunActionSource
    {
        public List<(long Id, FixRequest Request)> Fixes { get; } = [];
        public List<(long Id, AcceptRequest Request)> Accepts { get; } = [];
        private static readonly Task<RunActionResultDto> Ok = Task.FromResult(new RunActionResultDto(true, "done"));

        public Task<RunActionResultDto> FixRunAsync(long runId, FixRequest request) { Fixes.Add((runId, request)); return Ok; }
        public Task<RunActionResultDto> AcceptRunAsync(long runId, AcceptRequest request) { Accepts.Add((runId, request)); return Ok; }
        public Task<RunActionResultDto> StopRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> HoldRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> UnholdRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> ResumeRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> RetryRunAsync(long runId, RetryRequest request) => Ok;
        public Task<RunActionResultDto> UnblockRunAsync(long runId, UnblockRequest request) => Ok;
        public Task<RunActionResultDto> ProceedRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> CleanRunAsync(long runId) => Ok;
        public Task<RunActionResultDto> OpenPullRequestAsync(long runId) => Ok;
    }
}
