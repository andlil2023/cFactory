using Bunit;
using CFactory.Contracts;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Dashboard.Components.Pages;
using Markdig;
using Markdig.Syntax;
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
        Services.AddSingleton<IRunActionSource>(_actions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Factory_verification_is_loaded_and_updated_independently_of_agent_output(bool initiallyLoaded)
    {
        var run = Run(7);
        var execution = new ExecutionDto(1, 7, "implement", "agent", "model", "Running", T0, null, 0, 0, null);
        var start = new OutputEventDto(1, 2, T0.AddMinutes(2), "system", "verify host-tests: dotnet test");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Executions = [execution], Output = initiallyLoaded ? [start] : [] };
        var cut = RenderDetail(7);
        if (!initiallyLoaded)
        {
            _store.Append(7, Out(0, "verify host-tests: dotnet test"));
            _store.Append(7, Out(1, "verify host-tests: dotnet test", "system", exec: 99));
            Assert.DoesNotContain("Verifying:", cut.Find(".run-progress").TextContent);
            _store.Append(7, start);
        }
        cut.WaitForAssertion(() => Assert.Contains("cFactory — Verifying: host-tests", cut.Find(".run-progress").TextContent));
        Expand(cut);
        _store.Append(7, new(1, 3, T0.AddMinutes(3), "system", "verify host-tests: passed in 1:00"));
        cut.WaitForAssertion(() =>
        {
            var overview = cut.Find(".run-progress").TextContent;
            Assert.DoesNotContain("Verifying:", overview);
            Assert.Contains("Verification elapsed: 1:00", overview);
            Assert.Equal("Verification: Passed", cut.Find(".progress-badge.badge-pass").GetAttribute("aria-label"));
            Assert.Contains("Attempt execution elapsed:", overview);
            Assert.DoesNotContain("coding", overview);
            Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        });
    }

    [Fact]
    public void Verification_start_survives_capped_log_and_resets_on_run_navigation()
    {
        var run = Run(7);
        var execution = new ExecutionDto(1, 7, "implement", "agent", "model", "Running", T0, null, 0, 0, null);
        var output = new List<OutputEventDto> { new(1, 0, T0.AddMinutes(2), "system", "verify host-tests: dotnet test") };
        output.AddRange(Enumerable.Range(1, 2100).Select(n => Out(n, "command output", "verify")));
        _source.Details[7] = Detail(run) with { Executions = [execution], Output = output };
        _source.Details[8] = Detail(Run(8)) with { Executions = [execution with { RunId = 8 }] };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run, Run(8)]));
        var cut = RenderDetail(7);
        Assert.Contains("cFactory — Verifying: host-tests", cut.Find(".run-progress").TextContent);
        Assert.Equal(2000, Lines(cut).Length);
        Assert.DoesNotContain("verify host-tests: dotnet test", Lines(cut));
        _store.Append(7, new(1, 2101, T0.AddMinutes(3), "system", "verify host-tests: timed out after 1 min"));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Verification elapsed: 1:00", cut.Find(".run-progress").TextContent);
            Assert.Equal("Verification: Findings / fail", cut.Find(".progress-badge.badge-fail").GetAttribute("aria-label"));
        });
        cut.Render(p => p.Add(c => c.Id, 8));
        Assert.Empty(cut.FindAll(".progress-verification"));
        Assert.DoesNotContain("Verifying:", cut.Find(".run-progress").TextContent);
    }

    [Fact]
    public void Correction_history_is_visible_even_without_a_completed_review()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Reviews = [new ReviewDto(1, 41, "approved", "review", [], [], T0, 1)],
            VerdictAudits = [
                new(1, 1, 41, "completed", [new("F1", "<unsafe>", "must", "should", "missing evidence",
                    "downgraded", "Only advice")], 42, null, "answer"),
                new(2, 1, 43, "failed", [new("F2", "original", "must", null, "missing proof", "requested", null)],
                    44, "Missing corrections: F2", "<script>bad</script>")
            ]
        };
        var cut = RenderDetail(7);
        var decision = cut.Find(".reviews article .verdict-audit");
        Assert.Contains("Correction #42", decision.TextContent);
        Assert.Contains("must → should", decision.TextContent);
        Assert.Contains("Only advice", decision.TextContent);
        Assert.Contains("&lt;unsafe&gt;", decision.InnerHtml);
        var failed = cut.Find(".reviews > .verdict-audit");
        Assert.Contains("Missing corrections: F2", failed.TextContent);
        Assert.Contains("&lt;script&gt;", failed.InnerHtml);
    }

    [Fact]
    public void Task_review_blocker_ids_count_only_blockers_and_restart_per_execution()
    {
        var run = Run(7);
        var blocker = new ReviewFindingDto("must", "rule", "file.cs", 12, "first problem <unsafe>", "fix", "AC1", Origin: "regression");
        var advisory = new ReviewFindingDto("should", null, null, null, "advice", null);
        var second = blocker with { Problem = "second problem", Origin = null };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Reviews = [
                new ReviewDto(2, 47, "rejected", "task one", [], [blocker, advisory, second], T0, 1),
                new ReviewDto(3, 83, "approved", "task two", [], [advisory, second], T0, 2),
                new ReviewDto(2, 99, "rejected", "older taskless", [], [blocker], T0),
                new ReviewDto(4, 100, "rejected", "final", [], [blocker], T0, CriteriaResults: [new ReviewCriterionDto("AC1", false, "reason")])
            ]
        };

        var cut = RenderDetail(7);
        var articles = cut.FindAll(".reviews article.review");
        var first = articles.Single(a => a.TextContent.Contains("task one"));
        var rows = first.QuerySelectorAll("table.findings tbody tr");
        Assert.Contains("R47-B1", rows[0].TextContent);
        Assert.Contains("first problem <unsafe>", rows[0].TextContent);
        Assert.Contains("&lt;unsafe&gt;", rows[0].InnerHtml);
        Assert.Equal("rejected", first.QuerySelector(".review-outcome")!.TextContent);
        Assert.Contains("repair: regression", rows[0].TextContent);
        Assert.Contains("file.cs:12", rows[0].TextContent);
        Assert.Contains("AC1", rows[0].TextContent);
        Assert.Contains("fix", rows[0].TextContent);
        Assert.DoesNotContain("R47-B", rows[1].TextContent);
        Assert.Contains("R47-B2", rows[2].TextContent);
        var next = articles.Single(a => a.TextContent.Contains("task two")).QuerySelectorAll("table.findings tbody tr");
        Assert.DoesNotContain("R83-B", next[0].TextContent);
        Assert.Contains("R83-B1", next[1].TextContent);
        foreach (var summary in new[] { "older taskless", "final" })
        {
            var article = articles.Single(a => a.TextContent.Contains(summary));
            Assert.Null(article.GetAttribute("id"));
            Assert.DoesNotContain("-B1", article.TextContent);
            Assert.Contains("repair: regression", article.TextContent);
        }
        var final = articles.Single(a => a.TextContent.Contains("final"));
        Assert.Equal("Final review", final.QuerySelector(".review-head strong")!.TextContent);
        var criterion = Assert.Single(final.QuerySelectorAll("table.review-criteria tbody tr"));
        Assert.Equal(new[] { "AC1", "not met", "reason" },
            criterion.QuerySelectorAll("td").Select(cell => cell.TextContent).ToArray());
    }

    [Fact]
    public void External_completion_editor_reads_back_ordered_reports_and_keeps_history_after_retry()
    {
        var run = Run(7, "Stopped") with { Repo = "repo", FinishedAt = T0 };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);
        var cut = RenderDetail(7);
        Expand(cut);
        cut.WaitForAssertion(() => Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent));

        const string note = "  <a href='https://example.test/'>evidence</a>\n  https://example.test/  ";
        cut.Find(".external-completion-note").Input(note);
        cut.Find(".external-completion-save").Click();
        Assert.Equal("Reported completed outside factory", cut.Find(".external-completion-marker").TextContent);
        Assert.Equal(note, cut.Find(".external-completion-evidence").TextContent);
        Assert.Empty(cut.FindAll(".external-completion a"));

        cut.Find(".external-completion-correct").Click();
        cut.Find(".external-completion-note").Input("  revised  ");
        cut.Find(".external-completion-save").Click();
        cut.Find(".external-completion-withdraw").Click();
        Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
        cut.Find(".external-completion-save").Click();
        Assert.Equal(new (long, ExternalCompletionRequest)[]
        {
            (7, new(true, note)), (7, new(true, "  revised  ")), (7, new(false)), (7, new(true))
        }, reports.Writes.ToArray());
        Assert.Equal(5, reports.Reads); // initial history plus one persisted readback per action
        Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        Assert.Empty(_actions.Calls);

        var succeeded = run with { State = "Succeeded", FinishedAt = T0.AddHours(1) };
        _source.Detail = Detail(succeeded);
        _store.Apply(succeeded);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Reported completed outside factory", cut.Find(".external-completion-marker").TextContent);
            Assert.Empty(cut.FindAll(".external-completion-save, .external-completion-note, .external-completion-correct, .external-completion-withdraw"));
            var history = cut.FindAll(".external-completion-history li");
            Assert.Equal(4, history.Count);
            Assert.Equal(note, history[0].QuerySelector(".external-completion-evidence")!.TextContent);
            Assert.Equal("  revised  ", history[1].QuerySelector(".external-completion-evidence")!.TextContent);
            Assert.Contains("Not reported (withdrawal)", history[2].TextContent);
            Assert.Contains("Reported completed outside factory", history[3].TextContent);
            Assert.Equal(reports.Histories[7].Revisions.Select(r => r.CreatedAt.ToString("O")),
                history.Select(r => r.QuerySelector("time")!.GetAttribute("datetime")));
        });
    }

    [Theory]
    [InlineData("Failed", true, true, true)]
    [InlineData("Stopped", true, true, true)]
    [InlineData("Failed", false, true, false)]
    [InlineData("Stopped", true, false, false)]
    [InlineData("NeedsClarification", true, true, false)]
    [InlineData("Running", true, true, false)]
    public void External_completion_editor_requires_an_eligible_run(string state, bool repo, bool finished, bool editable)
    {
        var run = Run(7, state) with { Repo = repo ? "repo" : null, FinishedAt = finished ? T0 : null };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
            Assert.Equal(editable ? 1 : 0, cut.FindAll(".external-completion-save").Count);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void External_completion_refusal_survives_stale_full_state_resends_without_optimistic_reporting(bool resendWhileWritePending)
    {
        var run = Run(7, "Failed") with { Repo = "repo", FinishedAt = T0 };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        var gate = new TaskCompletionSource<RunActionResultDto>();
        reports.PendingWrite = gate.Task;
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".external-completion-save")));
        cut.Find(".external-completion-save").Click();
        Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
        Assert.True(cut.Find(".external-completion-save").HasAttribute("disabled"));
        if (resendWhileWritePending)
        {
            Assert.True(_store.SetConnected("c1", new FactoryStateDto("BOX", [run])));
            cut.WaitForAssertion(() =>
            {
                Assert.Equal(2, reports.Reads);
                Assert.True(cut.Find(".external-completion-save").HasAttribute("disabled"));
            });
        }
        gate.SetResult(new(false, "Report refused.") { ExternalCompletionIneligible = true });
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("Report refused.", cut.Find(".external-completion-error").TextContent);
            Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
            Assert.Equal(resendWhileWritePending ? 3 : 2, reports.Reads);
            Assert.Empty(cut.FindAll(".external-completion-save, .external-completion-note, .external-completion-correct, .external-completion-withdraw"));
        });

        // Neither newer report history nor another render of the stale state can restore the editor.
        reports.Histories[7] = new(7, [new(1, true, "recorded elsewhere", T0)]);
        _store.Apply(run with { OutputTokens = 205 });
        cut.Find(".external-completion-refresh").Click();
        Assert.Equal("recorded elsewhere", cut.Find(".external-completion-evidence").TextContent);
        Assert.Empty(cut.FindAll(".external-completion-save, .external-completion-note, .external-completion-correct, .external-completion-withdraw"));

        // The current factory resends the Failed row captured before retry. The new
        // generation reloads history, but does not make the stale row editable again.
        var readsBeforeResend = reports.Reads;
        var generationBeforeResend = _store.ConnectionGeneration;
        Assert.True(_store.SetConnected("c1", new FactoryStateDto("BOX", [run])));
        Assert.True(_store.ConnectionGeneration > generationBeforeResend);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(readsBeforeResend + 1, reports.Reads);
            Assert.Equal("Reported completed outside factory", cut.Find(".external-completion-marker").TextContent);
            Assert.Equal("recorded elsewhere", cut.Find(".external-completion-evidence").TextContent);
            Assert.Equal("Report refused.", cut.Find(".external-completion-error").TextContent);
            Assert.Empty(cut.FindAll(".external-completion-save, .external-completion-note, .external-completion-correct, .external-completion-withdraw"));
        });
        Assert.Single(reports.Writes);

        var failedAgain = run with { FinishedAt = T0.AddMinutes(10) };
        _store.Apply(failedAgain);
        cut.WaitForAssertion(() => Assert.Single(cut.FindAll(".external-completion-withdraw")));

        _store.SetDisconnected("c1");
        cut.WaitForAssertion(() => Assert.Contains("factory is disconnected", cut.Find(".external-completion").TextContent));
        Assert.Empty(cut.FindAll(".external-completion-marker, .external-completion-save"));
        reports.Histories.Clear();
        _store.SetConnected("c2", new FactoryStateDto("BOX", [run]));
        cut.WaitForAssertion(() => Assert.Contains("history unavailable.", cut.Find(".external-completion").TextContent));
        Assert.Empty(cut.FindAll(".external-completion-marker, .external-completion-save"));
        reports.Histories[7] = new(7, [new(1, true, "recorded elsewhere", T0)]);
        cut.Find(".external-completion-refresh").Click();
        Assert.Equal("Reported completed outside factory", cut.Find(".external-completion-marker").TextContent);
        Assert.Equal("recorded elsewhere", cut.Find(".external-completion-evidence").TextContent);

        // The withdrawal succeeds, but a missing readback must not be shown as an empty history.
        reports.PendingWrite = null;
        reports.PendingRead = Task.FromResult<ExternalCompletionHistoryDto?>(null);
        cut.Find(".external-completion-withdraw").Click();
        Assert.False(reports.Histories[7].Reported);
        Assert.Contains("history unavailable.", cut.Find(".external-completion").TextContent);
        Assert.Empty(cut.FindAll(".external-completion-marker"));
        reports.PendingRead = null;
        cut.Find(".external-completion-refresh").Click();
        Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
    }

    [Fact]
    public async Task Replayed_save_cannot_remove_the_note_but_a_new_blank_correction_can()
    {
        var run = Run(7, "Stopped") with { Repo = "repo", FinishedAt = T0 };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        cut.WaitForElement(".external-completion-note").Input("original note");
        var oldSave = cut.FindComponent<ExternalCompletionEditor>().Instance.OnSave;
        cut.Find(".external-completion-save").Click();
        cut.WaitForAssertion(() => Assert.Equal("original note", cut.Find(".external-completion-evidence").TextContent));

        await cut.InvokeAsync(() => oldSave.InvokeAsync());
        Assert.Equal("original note", Assert.Single(reports.Histories[7].Revisions).Note);
        Assert.Single(reports.Writes);

        cut.Find(".external-completion-correct").Click();
        await cut.InvokeAsync(() => oldSave.InvokeAsync());
        Assert.Single(reports.Writes);
        cut.Find(".external-completion-save").Click();
        Assert.Equal((7L, new ExternalCompletionRequest(true)), reports.Writes.Last());
        Assert.Collection(reports.Histories[7].Revisions,
            original => Assert.Equal("original note", original.Note), correction => Assert.Null(correction.Note));
    }

    [Fact]
    public async Task Delayed_withdrawal_from_previous_factory_cannot_modify_same_run_id_on_replacement()
    {
        var run = Run(7, "Stopped") with { Repo = "repo", FinishedAt = T0 };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, [new(1, true, "factory A", T0)]);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("A", [run]));
        var cut = RenderDetail(7);
        cut.WaitForAssertion(() => Assert.Equal("factory A", cut.Find(".external-completion-evidence").TextContent));
        var oldWithdraw = cut.FindComponent<ExternalCompletionEditor>().Instance.OnWithdraw;
        Assert.True(oldWithdraw.HasDelegate);

        _store.SetDisconnected("c1");
        reports.Histories[7] = new(7, [new(1, true, "factory B", T0)]);
        _store.SetConnected("c2", new FactoryStateDto("B", [run with { Repo = "other-repo" }]));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("factory B", cut.Find(".external-completion-evidence").TextContent);
            Assert.False(cut.Find(".external-completion-withdraw").HasAttribute("disabled"));
        });

        // Deliver the previous render's actual event callback after the new editor becomes usable.
        await cut.InvokeAsync(() => oldWithdraw.InvokeAsync());
        Assert.Empty(reports.Writes);
        Assert.Equal("Reported completed outside factory", cut.Find(".external-completion-marker").TextContent);

        cut.Find(".external-completion-withdraw").Click();
        Assert.Equal((7L, new ExternalCompletionRequest(false)), Assert.Single(reports.Writes));
        Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
    }

    [Fact]
    public async Task Navigating_to_another_run_cancels_the_old_external_completion_read()
    {
        var run = Run(7, "Stopped") with { Repo = "repo", FinishedAt = T0 };
        var next = run with { Id = 8 };
        var reports = new FakeReliabilitySource();
        var gate = new TaskCompletionSource<ExternalCompletionHistoryDto?>();
        reports.PendingRead = gate.Task;
        reports.Histories[8] = new(8, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run, next]));
        var cut = RenderDetail(7);
        Assert.Contains("Loading external-completion history", cut.Find(".external-completion").TextContent);
        var oldRead = reports.ReadToken;
        reports.PendingRead = null;
        cut.Render(p => p.Add(c => c.Id, 8));
        Assert.True(oldRead.IsCancellationRequested);
        await cut.InvokeAsync(() => { gate.SetResult(new(7, [new(1, true, "old run note", T0)])); });
        Assert.Equal("Not reported", cut.Find(".external-completion-marker").TextContent);
        Assert.DoesNotContain("old run note", cut.Find(".external-completion").TextContent);
    }

    private sealed class FakeReliabilitySource : IReliabilitySource
    {
        public Dictionary<long, ExternalCompletionHistoryDto> Histories { get; } = [];
        public List<(long, ExternalCompletionRequest)> Writes { get; } = [];
        public int Reads { get; private set; }
        public Task<RunActionResultDto>? PendingWrite { get; set; }
        public Task<ExternalCompletionHistoryDto?>? PendingRead { get; set; }
        public CancellationToken ReadToken { get; private set; }

        public Task<ExternalCompletionHistoryDto?> GetExternalCompletionAsync(long runId, long connectionGeneration,
            CancellationToken cancellationToken)
        {
            Reads++;
            ReadToken = cancellationToken;
            return PendingRead ?? Task.FromResult<ExternalCompletionHistoryDto?>(Histories.GetValueOrDefault(runId));
        }

        public async Task<RunActionResultDto> SetExternalCompletionAsync(long runId, long connectionGeneration,
            ExternalCompletionRequest request)
        {
            Writes.Add((runId, request));
            var result = PendingWrite is { } pending ? await pending : new RunActionResultDto(true, "Saved");
            if (result.Success)
            {
                var previous = Histories[runId];
                var revision = previous.Revisions.Count + 1;
                Histories[runId] = previous with
                {
                    Revisions = [.. previous.Revisions, new(revision, request.Reported == true, request.Note, T0.AddMinutes(revision))]
                };
            }
            return result;
        }
    }

    private readonly FakeActionSource _actions = new();

    private static RunDto Run(long id, string state = "Running", string? failure = null, string sha = "0123456789abcdef0123") =>
        new(id, "pbi:42", $"title {id}", state, failure, sha, T0, T0, null, "haiku", 1000, 204);

    private static OutputEventDto Out(int seq, string text, string kind = "assistant", long exec = 1) =>
        new(exec, seq, T0.AddSeconds(seq), kind, text);

    private static RunDetailDto Detail(RunDto run, string snapshot = "snapshot", params OutputEventDto[] output) =>
        new(run, snapshot, [], output);

    private IRenderedComponent<RunDetail> RenderDetail(long id, bool waitForSnapshot = true)
    {
        var cut = Render<RunDetail>(p => p.Add(c => c.Id, id));
        if (_source.Gate is null && (_source.Details.ContainsKey(id) || _source.Detail?.Run.Id == id))
            cut.WaitForAssertion(() =>
            {
                Assert.Single(cut.FindAll("[data-detail-section='snapshot'] .snapshot"));
                // Avoid interacting with bUnit's DOM while the background parse is
                // applying its render. Tests of that overlap explicitly opt out.
                if (waitForSnapshot)
                    Assert.Empty(cut.FindAll("[data-detail-section='snapshot'] .snapshot [role='status']"));
            });
        return cut;
    }

    private static void Expand(IRenderedComponent<RunDetail> cut)
    {
        if (cut.Find(".output-section .output-toggle").GetAttribute("aria-expanded") != "true")
        {
            cut.Find(".output-section .output-toggle").Click();
            // The snapshot can still be rendering when bUnit dispatches the click.
            cut.WaitForElement(".output-log");
        }
    }

    // Reads the output lines, expanding the section first when it is collapsed.
    private static string[] Lines(IRenderedComponent<RunDetail> cut)
    {
        Expand(cut);
        return [.. cut.FindAll(".output-log .line .text").Select(e => e.TextContent)];
    }

    [Fact]
    public void A_run_with_a_pull_request_shows_a_link_to_it()
    {
        var run = Run(7, "Succeeded") with { PullRequestId = 12, PullRequestUrl = "https://dev.azure.com/o/p/_git/r/pullrequest/12" };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        var link = cut.Find("a.pull-request-link");
        Assert.Equal("https://dev.azure.com/o/p/_git/r/pullrequest/12", link.GetAttribute("href"));
        Assert.Contains("12", link.TextContent);
    }

    [Fact]
    public void A_run_without_a_pull_request_shows_no_link()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        Assert.Empty(RenderDetail(7).FindAll("a.pull-request-link"));
    }

    [Fact]
    public void Output_is_collapsed_by_default_and_the_header_shows_the_count()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "second"));

        var cut = RenderDetail(7);

        Assert.Empty(cut.FindAll(".output-log"));
        Assert.Equal("false", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        var header = cut.Find(".output-section .output-header").TextContent;
        Assert.Contains("Agent output", header);
        Assert.Contains("2 lines", header);
    }

    [Fact]
    public void Output_toggle_expands_and_collapses()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        cut.Find(".output-toggle").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
            Assert.Equal(["first"], [.. cut.FindAll(".output-log .line .text").Select(e => e.TextContent)]);
        });

        cut.Find(".output-toggle").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("false", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
            Assert.Empty(cut.FindAll(".output-log"));
        });
    }

    [Fact]
    public void Live_output_while_collapsed_updates_the_count_and_stays_collapsed()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        _store.Append(7, Out(1, "live line"));

        cut.WaitForAssertion(() => Assert.Contains("2 lines", cut.Find(".output-header").TextContent));
        Assert.Empty(cut.FindAll(".output-log"));
        _store.Apply(Run(7, "Failed", failure: "it broke"));
        cut.WaitForAssertion(() => Assert.Contains("it broke", cut.Markup));
        Assert.Empty(cut.FindAll(".output-log"));
    }

    [Fact]
    public void Expanded_state_survives_new_output_and_resets_when_the_id_changes()
    {
        var one = Run(1);
        var two = Run(2);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [one, two]));
        _source.Details[1] = Detail(one, "s", Out(0, "from one"));
        _source.Details[2] = Detail(two, "s", Out(0, "from two", exec: 2));
        var cut = RenderDetail(1);
        Expand(cut);

        _store.Append(1, Out(1, "more"));
        cut.WaitForAssertion(() => Assert.Equal(["from one", "more"],
            [.. cut.FindAll(".output-log .line .text").Select(e => e.TextContent)]));

        cut.Render(p => p.Add(c => c.Id, 2));

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("title 2", cut.Markup);
            Assert.Empty(cut.FindAll(".output-log"));
            Assert.Contains("1 line", cut.Find(".output-header").TextContent);
        });
    }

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
        Expand(cut);

        var error = cut.Find(".line-error");
        Assert.Contains("error", error.QuerySelector(".kind")!.TextContent);
        Assert.Contains("boom", error.TextContent);
        Assert.NotEmpty(cut.FindAll(".line-system"));
    }

    [Fact]
    public void Detail_for_an_unknown_run_says_not_found()
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", []));

        var cut = RenderDetail(999);

        Assert.Contains("Run not found.", cut.Markup);
    }

    [Fact]
    public void Detail_has_no_back_link()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.Empty(cut.FindAll(".crumb"));
        Assert.DoesNotContain("All runs", cut.Markup);
    }

    [Fact]
    public async Task Snapshot_disclosure_shows_loading_until_background_parse_completes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<Func<string, MarkdownDocument>>(_ => text =>
        {
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Markdown.Parse(text);
        });
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "## Heading\n\n- **item**\n\n```\n# code\n```");
        try
        {
            var cut = RenderDetail(7, waitForSnapshot: false);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var toggle = Disclosure(cut, "snapshot");
            var id = toggle.GetAttribute("aria-controls");
            toggle.Click();
            var panel = cut.Find($"#{id}");
            Assert.False(panel.HasAttribute("hidden"));
            Assert.Equal("true", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
            Assert.Contains("Loading snapshot", panel.QuerySelector("[role=status]")!.TextContent);
            Assert.DoesNotContain("## Heading", panel.TextContent);
            Assert.DoesNotContain("```", panel.TextContent);
            release.TrySetResult();
            cut.WaitForAssertion(() =>
            {
                var rendered = cut.Find($"#{id}");
                Assert.Equal("Heading", rendered.QuerySelector("h2")!.TextContent);
                Assert.Equal("item", rendered.QuerySelector("ul li strong")!.TextContent);
                Assert.Contains("# code", rendered.QuerySelector("pre code")!.TextContent);
            });
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Policy_click_while_snapshot_parses_takes_effect_once_and_persists()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<Func<string, MarkdownDocument>>(_ => text =>
        {
            started.TrySetResult();
            release.Task.GetAwaiter().GetResult();
            return Markdown.Parse(text);
        });
        var run = Run(7, "Succeeded");
        _source.Detail = Detail(run, "# Snapshot");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var reads = 0;
        _source.PolicyReader = (_, _) =>
        {
            reads++;
            return Task.FromResult<RunPolicyDetailDto?>(null);
        };
        try
        {
            var cut = RenderDetail(7, waitForSnapshot: false);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var toggle = Disclosure(cut, "request-policy");
            Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
            await toggle.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
            Assert.Equal(1, reads);
            Assert.Equal("true", Disclosure(cut, "request-policy").GetAttribute("aria-expanded"));
            Assert.Single(cut.FindAll(".policy-evidence"));

            release.TrySetResult();
            cut.WaitForAssertion(() => Assert.Equal("Snapshot", cut.Find(".snapshot h1").TextContent));
            Assert.Equal(1, reads);
            Assert.Equal("true", Disclosure(cut, "request-policy").GetAttribute("aria-expanded"));
            Assert.Single(cut.FindAll(".policy-evidence"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task Snapshot_discards_a_late_parse_after_text_changes()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Services.AddSingleton<Func<string, MarkdownDocument>>(_ => text =>
        {
            if (text == "# Old")
            {
                started.TrySetResult();
                release.Task.GetAwaiter().GetResult();
            }
            var document = Markdown.Parse(text);
            if (text == "# Old") completed.TrySetResult();
            return document;
        });
        try
        {
            var cut = Render<SnapshotMarkdown>(p => p.Add(c => c.Text, "# Old"));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cut.Render(p => p.Add(c => c.Text, "# New"));
            cut.WaitForAssertion(() => Assert.Equal("New", cut.Find("h1").TextContent));
            var renders = cut.RenderCount;
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cut.WaitForAssertion(() =>
            {
                Assert.True(cut.RenderCount > renders);
                Assert.Equal("New", cut.Find("h1").TextContent);
            });
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public void Detail_snapshot_renders_markdown_and_keeps_html_inert_in_accessible_disclosure()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "## Heading\n\n- first **bold**\n- second\n\n```\n# not a heading\n**not bold**\n```\n\n<script>alert(1)</script>\n\nInline <img src=x onerror=alert(1)> and **real**.");
        var cut = RenderDetail(7);
        var toggle = Disclosure(cut, "snapshot");
        Assert.Equal("BUTTON", toggle.TagName);
        Assert.Equal("H2", toggle.ParentElement!.TagName);
        Assert.Contains("PBI snapshot", toggle.TextContent);
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        var contentId = toggle.GetAttribute("aria-controls");
        Assert.True(cut.Find($"#{contentId}").HasAttribute("hidden"));
        toggle.Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find($"#{contentId}").QuerySelector("h2")));
        var panel = cut.Find($"#{contentId}");
        Assert.Equal("true", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
        Assert.False(panel.HasAttribute("hidden"));
        Assert.Equal("Heading", panel.QuerySelector("h2")!.TextContent);
        var items = panel.QuerySelectorAll("ul > li");
        Assert.Equal(2, items.Length);
        Assert.Equal("bold", items[0].QuerySelector("strong")!.TextContent);
        Assert.Contains("second", items[1].TextContent);
        var code = panel.QuerySelector("pre > code")!;
        Assert.Contains("# not a heading", code.TextContent);
        Assert.Contains("**not bold**", code.TextContent);
        Assert.Empty(code.QuerySelectorAll("h1, strong"));
        Assert.Contains("<script>alert(1)</script>", panel.TextContent);
        Assert.Contains("<img src=x onerror=alert(1)>", panel.TextContent);
        Assert.Empty(panel.QuerySelectorAll("script, img, [onerror]"));
        Assert.Contains(panel.QuerySelectorAll("strong"), e => e.TextContent == "real");
        Disclosure(cut, "snapshot").Click();
        Assert.Equal("false", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
        Assert.True(cut.Find($"#{contentId}").HasAttribute("hidden"));
    }

    [Fact]
    public void Snapshot_preserves_nested_markdown_hard_breaks_and_ordered_list_start()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "> ## Acceptance\n>\n> - Save **changes**\n\nOwner: Ada  \nReviewer: Lin\n\n3. Deploy to staging\n4. Verify the rollout");
        var cut = RenderDetail(7);
        var toggle = Disclosure(cut, "snapshot");
        var id = toggle.GetAttribute("aria-controls");
        toggle.Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find($"#{id}").QuerySelector("blockquote h2")));
        var panel = cut.Find($"#{id}");
        Assert.Equal("Acceptance", panel.QuerySelector("blockquote h2")!.TextContent);
        Assert.Equal("changes", panel.QuerySelector("blockquote ul > li strong")!.TextContent);
        var paragraph = panel.QuerySelectorAll("p").Single(p => p.TextContent.Contains("Owner: Ada"));
        Assert.NotNull(paragraph.QuerySelector("br"));
        Assert.Contains("Reviewer: Lin", paragraph.TextContent);
        var list = panel.QuerySelector("ol")!;
        Assert.Equal("3", list.GetAttribute("start"));
        Assert.Equal(new[] { "Deploy to staging", "Verify the rollout" }, list.QuerySelectorAll("li").Select(li => li.TextContent));
    }

    [Theory]
    [InlineData("JaVaScRiPt:alert%281%29")]
    [InlineData("data:text/html,hello")]
    public void Snapshot_unsafe_links_are_not_actionable(string destination)
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, $"[readable label]({destination})");
        var cut = RenderDetail(7);
        var toggle = Disclosure(cut, "snapshot");
        var id = toggle.GetAttribute("aria-controls");
        toggle.Click();
        cut.WaitForAssertion(() => Assert.NotNull(cut.Find($"#{id}").QuerySelector("p")));
        var panel = cut.Find($"#{id}");
        Assert.Contains("readable label", panel.TextContent);
        Assert.Empty(panel.QuerySelectorAll("a"));
    }

    [Fact]
    public void Snapshot_plain_prose_remains_readable()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "First paragraph, with punctuation & more.\n\nResearch &amp; development. Contact <ops@example.org> today.");
        var cut = RenderDetail(7);
        var toggle = Disclosure(cut, "snapshot");
        var id = toggle.GetAttribute("aria-controls");
        toggle.Click();
        cut.WaitForAssertion(() =>
        {
            var panel = cut.Find($"#{id}");
            Assert.Equal(new[] { "First paragraph, with punctuation & more.", "Research & development. Contact ops@example.org today." }, panel.QuerySelectorAll("p").Select(p => p.TextContent));
            Assert.Empty(panel.QuerySelectorAll("a"));
        });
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
            Assert.Contains("now visible", string.Join("|", Lines(cut)));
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

    [Fact]
    public void Detail_renders_only_the_last_2000_lines_and_says_how_many_are_hidden()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", [.. Enumerable.Range(0, 2500).Select(i => Out(i, $"line {i}"))]);

        var cut = RenderDetail(7);

        var lines = Lines(cut); // expands the section
        Assert.Equal(2000, lines.Length);
        Assert.Equal("line 500", lines[0]);
        Assert.Equal("line 2499", lines[^1]);
        Assert.Contains("500 earlier lines hidden", cut.Find(".output-hidden").TextContent);
    }

    [Fact]
    public void Detail_does_not_show_a_hidden_line_that_arrives_again()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", [.. Enumerable.Range(0, 2500).Select(i => Out(i, $"line {i}"))]);
        var cut = RenderDetail(7);

        _store.Append(7, Out(3, "line 3"));
        _store.Append(7, Out(2500, "line 2500"));

        cut.WaitForAssertion(() =>
        {
            var lines = Lines(cut);
            Assert.Equal("line 2500", lines[^1]);
            Assert.Equal(2000, lines.Length);
            Assert.DoesNotContain("line 3", lines);
            Assert.Contains("501 earlier lines hidden", cut.Find(".output-hidden").TextContent);
        });
    }

    private static TaskDto TaskOf(int number, string state = "Done", int plan = 1) =>
        new(number, plan, $"task {number}", "d", ["AC1"], [], state, 1, null, []);

    private static ExecutionDto ExecOf(long id, int? task) =>
        new(id, 7, "implement", "implement", "opus", "Succeeded", T0, T0.AddMinutes(1), 1, 1, null, 1, task);

    private IRenderedComponent<RunDetail> RenderWith(Func<RunDetailDto, RunDetailDto> change)
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = change(Detail(run));
        return RenderDetail(7);
    }

    [Theory]
    [InlineData("Succeeded")]
    [InlineData("Failed")]
    [InlineData("NeedsClarification")]
    public async Task Finished_run_opens_when_task_evidence_arrives_after_external_completion_mounts(string state)
    {
        var run = Run(7, state) with { Repo = "repo", FinishedAt = T0 };
        var reports = new FakeReliabilitySource();
        reports.Histories[7] = new(7, []);
        Services.AddSingleton<IReliabilitySource>(reports);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.Gate = gate.Task;
        _source.Detail = Detail(run) with
        {
            TaskCompletion = [new(7, 1, "Work remaining", "Unknown", "Not established",
                [new("AC1", "Inspect boundary", "Test", null)], [], [], [], null)]
        };

        var cut = RenderDetail(7);
        var external = cut.FindComponent<ExternalCompletionBlock>().Instance;
        Assert.Empty(cut.FindAll(".task-completion"));
        await cut.InvokeAsync(() => gate.SetResult());
        cut.WaitForAssertion(() => Assert.Contains("Inspect boundary", cut.Find(".task-completion").TextContent));
        Assert.Same(external, cut.FindComponent<ExternalCompletionBlock>().Instance);
    }

    [Fact]
    public void Task_completion_reloads_on_gate_update_task_change_and_reconnect_without_leaking_into_legacy_runs()
    {
        var run = Run(7);
        var legacy = Run(8);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run, legacy]));
        TaskCompletionDto Goal(int number, string state) => new(7, number, state, "Unknown", "Not established",
            [new("AC" + number, "Inspect boundary " + number, "Test", null)], [], [], [], null);
        _source.Details[7] = Detail(run) with { TaskCompletion = [Goal(1, "Work remaining")] };
        _source.Details[8] = Detail(legacy);
        var cut = RenderDetail(7);
        Assert.Contains("Inspect boundary 1", cut.Find(".task-completion").TextContent);
        var toggle = Disclosure(cut, "task-completion");
        Assert.Contains("Task completion", toggle.TextContent);
        Assert.Contains("(1)", toggle.TextContent);
        Assert.Equal("false", toggle.GetAttribute("aria-expanded"));
        toggle.Click();
        _source.Details[7] = Detail(run) with { TaskCompletion = [Goal(2, "External decision needed")] };
        _store.Append(7, Out(1, "", "task-gate"));
        cut.WaitForAssertion(() => Assert.Contains("External decision needed", cut.Find(".task-completion").TextContent));
        Assert.DoesNotContain("Inspect boundary 1", cut.Markup);
        _store.SetDisconnected("c1");
        _source.Details[7] = Detail(run) with { TaskCompletion = [Goal(3, "Factory budget exhausted")] };
        _store.SetConnected("c2", new FactoryStateDto("BOX", [run, legacy]));
        cut.WaitForAssertion(() => Assert.Contains("Factory budget exhausted", cut.Find(".task-completion").TextContent));
        Assert.DoesNotContain("Inspect boundary 2", cut.Markup);
        Assert.Equal("true", Disclosure(cut, "task-completion").GetAttribute("aria-expanded"));
        cut.Render(p => p.Add(c => c.Id, 8));
        _store.Append(7, Out(2, "", "task-gate"));
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll(".task-completion")));
        Assert.DoesNotContain("Inspect boundary", cut.Markup);
        Assert.Empty(cut.FindAll("[data-detail-section='task-completion']"));
        cut.Render(p => p.Add(c => c.Id, 7));
        cut.WaitForAssertion(() => Assert.Equal("false", Disclosure(cut, "task-completion").GetAttribute("aria-expanded")));
    }

    [Fact]
    public void A_run_with_several_tasks_shows_the_tasks_block_above_executions()
    {
        var cut = RenderWith(d => d with { Tasks = [TaskOf(1), TaskOf(2, "Running")], Executions = [ExecOf(1, 1)] });

        Assert.Equal(["tasks", "executions"],
            cut.FindAll("section[data-section]").Select(s => s.GetAttribute("data-section")!).Take(2));
        Assert.Contains("Task", cut.FindAll("section.executions th").Select(h => h.TextContent));
    }

    [Fact]
    public void A_run_with_one_task_and_no_re_plan_has_no_tasks_block_and_no_task_column()
    {
        var cut = RenderWith(d => d with { Tasks = [TaskOf(1)], Replans = [], Executions = [ExecOf(1, 1)] });

        Assert.Empty(cut.FindAll("section.tasks"));
        Assert.DoesNotContain("Task", cut.FindAll("section.executions th").Select(h => h.TextContent));
    }

    [Fact]
    public void A_one_task_run_that_was_re_planned_shows_the_block()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(2, "Running", plan: 2)],
            Replans = [new ReplanDto(2, 1, true, "split", [], T0)],
            Executions = [ExecOf(1, 2)],
        });

        Assert.Single(cut.FindAll("section.tasks"));
        Assert.Contains("Task", cut.FindAll("section.executions th").Select(h => h.TextContent));
    }

    [Fact]
    public void A_detail_without_tasks_renders_as_before()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = null,
            Replans = null,
            Executions = [ExecOf(1, null)],
            Feedback = [new AttemptFeedbackDto("build", 1, "verify", "exit-code", "s", "", [])],
        });

        Assert.Empty(cut.FindAll("section.tasks"));
        Assert.DoesNotContain("Task", cut.FindAll("section.executions th").Select(h => h.TextContent));
        Assert.Equal("Attempt 1 · build · exit-code", cut.Find(".attempt-head").TextContent.Trim());
    }

    [Fact]
    public void Reviews_show_history_on_the_corresponding_findings_only()
    {
        var cut = RenderWith(d => d with
        {
            Reviews = [new ReviewDto(2, 1, "rejected", "summary", [],
            [
                new ReviewFindingDto("must", null, "a.cs", 1, "first", null, History: "new"),
                new ReviewFindingDto("should", null, "b.cs", 2, "second", null, History: "repeat"),
                new ReviewFindingDto("must", null, "c.cs", 3, "legacy", null),
            ], T0)],
        });
        var rows = cut.FindAll("table.findings tbody tr");
        Assert.Equal(3, rows.Count);
        Assert.Equal("new", rows[0].QuerySelector(".finding-history")!.TextContent);
        Assert.Contains("first", rows[0].TextContent);
        Assert.Equal("repeat", rows[1].QuerySelector(".finding-history")!.TextContent);
        Assert.Contains("second", rows[1].TextContent);
        Assert.Null(rows[2].QuerySelector(".finding-history"));
        Assert.Contains("legacy", rows[2].TextContent);
    }

    [Fact]
    public void A_review_heading_without_a_task_reads_attempt_and_outcome()
    {
        var cut = RenderWithReviews(Review(1, "approved", "ok"));

        Assert.Equal("Attempt 1 approved", cut.Find(".review-head").TextContent.Trim());
    }

    [Fact]
    public void A_review_heading_with_a_task_reads_task_attempt_and_outcome()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2, "Running")],
            Reviews = [new ReviewDto(1, 1, "approved", "ok", [], [], T0, 2)],
        });

        Assert.Equal("Task 2 · Attempt 1 approved", cut.Find(".review-head").TextContent.Trim());
    }

    [Fact]
    public void Attempt_and_review_headings_name_the_task()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2, "Running")],
            Feedback =
            [
                new AttemptFeedbackDto("build", 1, "verify", "exit-code", "s", "", [], 2),
                new AttemptFeedbackDto("test", 1, "verify", "tests", "s", "", []),
                new AttemptFeedbackDto("build", 1, "verify", "exit-code", "failed", "first line\nsecond line", [], 2),
            ],
            Reviews = [new ReviewDto(1, 1, "approved", "ok", [], [], T0, 2)],
        });

        var heads = cut.FindAll(".attempt-head").Select(h => h.TextContent.Trim()).ToArray();
        Assert.Equal("Task 2 · Attempt 1 · build · exit-code", heads[0]);
        Assert.Equal("Attempt 1 · test · tests", heads[1]);
        var cards = cut.FindAll("article.attempt");
        Assert.Equal("s", cards[0].QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Empty(cards[0].QuerySelectorAll("details, a"));
        Assert.Equal("failed", cards[2].QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Equal("first line\nsecond line", cards[2].QuerySelector("details pre")!.TextContent);
        Assert.Empty(cards[2].QuerySelectorAll("a"));
        Assert.StartsWith("Task 2 · Attempt 1", cut.Find(".review-head").TextContent.Trim());
    }

    [Fact]
    public void Numbered_reviews_are_sorted_by_task_attempt_and_stable_timestamp()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2)],
            Reviews =
            [
                Review(1, "approved", "task 2 attempt 1") with { Task = 2, At = T0 },
                Review(2, "approved", "task 1 attempt 2") with { Task = 1, At = T0.AddMinutes(2) },
                Review(1, "approved", "newer") with { Task = 1, At = T0.AddMinutes(3) },
                Review(1, "approved", "old first") with { Task = 1, At = T0 },
                Review(1, "approved", "old second") with { Task = 1, At = T0 },
            ],
        });

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "old first", "old second", "newer", "task 1 attempt 2", "task 2 attempt 1" },
            articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Task 1 · Attempt 1 approved", "Task 1 · Attempt 1 approved", "Task 1 · Attempt 1 approved", "Task 1 · Attempt 2 approved", "Task 2 · Attempt 1 approved" },
            articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
    }

    [Fact]
    public void Legacy_taskless_slot_is_preserved_when_numbered_reviews_change_order()
    {
        var cut = RenderWithReviews(
            Review(1, "approved", "task two") with { Task = 2 },
            Review(2, "approved", "ordinary"),
            Review(3, "approved", "task one") with { Task = 1 });

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "task one", "ordinary", "task two" },
            articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Attempt 3 approved", "Attempt 2 approved", "Attempt 1 approved" },
            articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
    }

    [Fact]
    public void Multi_task_reviews_put_taskless_finals_last_in_attempt_and_time_order()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2)],
            Reviews =
            [
                Review(2, "approved", "final later attempt") with { At = T0 },
                Review(1, "approved", "final newer") with { At = T0.AddMinutes(2) },
                Review(1, "approved", "task one") with { Task = 1 },
                Review(1, "approved", "final older") with { At = T0.AddMinutes(1) },
                Review(2, "approved", "task two") with { Task = 2 },
            ],
        });

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "task one", "task two", "final older", "final newer", "final later attempt" },
            articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Task 1 · Attempt 1 approved", "Task 2 · Attempt 2 approved", "Final review approved", "Final review approved", "Final review approved" },
            articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
    }

    [Fact]
    public void Taskless_criteria_review_is_final_even_when_task_display_is_inactive()
    {
        var cut = RenderWithReviews(
            Review(1, "approved", "final") with { Criteria = [new ReviewCriterionDto("AC1", true, "met")] },
            Review(2, "approved", "ordinary"));

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "ordinary", "final" }, articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Attempt 2 approved", "Final review approved" }, articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
    }

    [Fact]
    public void Ordinary_taskless_reviews_with_the_same_attempt_are_ordered_by_timestamp()
    {
        var cut = RenderWithReviews(
            Review(1, "approved", "newer") with { At = T0.AddMinutes(1) },
            Review(1, "approved", "older") with { At = T0 });

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "older", "newer" },
            articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Attempt 1 approved", "Attempt 1 approved" },
            articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
    }

    [Fact]
    public void Legacy_taskless_review_keeps_its_attempt_and_position_among_numbered_reviews()
    {
        var cut = RenderWithReviews(
            Review(3, "approved", "numbered later") with { Task = 2 },
            Review(2, "approved", "ordinary"),
            Review(1, "approved", "numbered earlier") with { Task = 1 });

        var articles = cut.FindAll("section.reviews article.review");
        Assert.Equal(new[] { "numbered earlier", "ordinary", "numbered later" },
            articles.Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        Assert.Equal(new[] { "Attempt 1 approved", "Attempt 2 approved", "Attempt 3 approved" },
            articles.Select(a => a.QuerySelector(".review-head")!.TextContent.Trim()));
        Assert.Empty(cut.FindAll("section.reviews article.final-review"));
    }

    [Fact]
    public void Detail_backfills_output_after_the_factory_reconnects()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        _store.SetDisconnected("c1");
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "during the gap"));
        _store.SetConnected("c2", new FactoryStateDto("BOX", [run]));

        cut.WaitForAssertion(() => Assert.Equal(["first", "during the gap"], Lines(cut)));
    }

    [Fact]
    public void Detail_loads_the_new_run_when_the_id_changes_during_a_load()
    {
        var one = Run(1);
        var two = Run(2);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [one, two]));
        var gate = new TaskCompletionSource();
        _source.Gate = gate.Task;
        _source.Details[1] = Detail(one, "s", Out(0, "from one"));
        _source.Details[2] = Detail(two, "s", Out(0, "from two", exec: 2));

        var cut = RenderDetail(1);
        cut.Render(p => p.Add(c => c.Id, 2));
        gate.SetResult();

        cut.WaitForAssertion(() => Assert.Equal(["from two"], Lines(cut)));
        Assert.Contains("title 2", cut.Markup);
    }

    [Fact]
    public void Detail_backfills_when_the_current_connection_resends_its_full_state()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "during the gap"));
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run])); // same connection: accepted, generation moves on

        cut.WaitForAssertion(() => Assert.Equal(["first", "during the gap"], Lines(cut)));
    }

    [Fact]
    public void Detail_loads_again_when_the_connection_changes_during_a_load()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "first"));
        var cut = RenderDetail(7);

        var gate = new TaskCompletionSource();
        _source.Gate = gate.Task;
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "second"));
        _store.SetDisconnected("c1");
        _store.SetConnected("c2", new FactoryStateDto("BOX", [run])); // load starts and waits at the gate
        _source.Detail = Detail(run, "s", Out(0, "first"), Out(1, "second"), Out(2, "third"));
        _store.SetDisconnected("c2");
        _store.SetConnected("c3", new FactoryStateDto("BOX", [run])); // generation changes in flight
        gate.SetResult();

        cut.WaitForAssertion(() => Assert.Equal(["first", "second", "third"], Lines(cut)));
    }

    private static RunDto RepoRun(long id, string? branch = null, string? commit = null) =>
        Run(id) with { Repo = "cfactory", Branch = branch, CommitSha = commit };

    [Fact]
    public void Detail_shows_repository_branch_commit_and_worktree()
    {
        var run = RepoRun(7, "cfactory/run-7", "0123456789abcdef");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { WorktreePath = @"C:\w\run-7" };

        var cut = RenderDetail(7);

        var meta = cut.Find("dl.meta").TextContent;
        Assert.Contains("cfactory", meta);
        Assert.Contains("cfactory/run-7", meta);
        Assert.Contains("0123456789ab", meta);
        Assert.DoesNotContain("0123456789abc", meta);
        Assert.Contains(@"C:\w\run-7", meta);
    }

    [Fact]
    public void Detail_for_a_summarise_run_shows_no_repository_fields()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.DoesNotContain("Repository", cut.Markup);
        Assert.Empty(cut.FindAll("[data-section=\"attempts\"]"));
        Assert.Empty(cut.FindAll("[data-section=\"changed-files\"]"));
    }

    [Fact]
    public void Detail_lists_attempt_feedback()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Feedback =
            [
                new AttemptFeedbackDto("implement", 1, "implement", "no-changes", "Agent changed nothing.", "tail of output", []),
                new AttemptFeedbackDto("implement", 2, "implement", "no-changes", "Still nothing.", "", []),
            ],
        };

        var cut = RenderDetail(7);

        var attempts = cut.FindAll(".attempt");
        Assert.Equal(2, attempts.Count);
        Assert.Equal("Attempt 1 · implement · no-changes", attempts[0].QuerySelector(".attempt-head")!.TextContent.Trim());
        Assert.Contains("Agent changed nothing.", attempts[0].QuerySelector(".attempt-summary")!.TextContent);
        Assert.Contains("tail of output", attempts[0].QuerySelector("details pre")!.TextContent);
        Assert.Empty(attempts[1].QuerySelectorAll("details"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Review_only_advisory_findings_remain_in_reviews_without_attempts(bool nullFeedback)
    {
        var finding = new ReviewFindingDto("should", "rule<a>", "src/<b>.cs", 42,
            "<script>advice</script>", "Use <safe> text.", "AC10");
        var review = Review(1, "approved", "Advisory <summary>", finding) with { Task = 2 };
        var cut = RenderWith(d => d with { Reviews = [review], Feedback = nullFeedback ? null : [] });

        Assert.Empty(cut.FindAll("[data-section='attempts']"));
        Assert.Empty(cut.FindAll("[data-detail-section='attempts']"));
        Disclosure(cut, "reviews").Click();
        var reviewArticle = cut.Find(".reviews .review");
        var expected = new[] { "should", "", "rule<a>", "src/<b>.cs:42", "AC10", "<script>advice</script>", "Use <safe> text." };
        Assert.Equal(expected, reviewArticle.QuerySelectorAll(".findings tbody td").Select(c => c.TextContent));
        Assert.Contains("Advisory <summary>", reviewArticle.TextContent);
        Assert.Contains("&lt;script&gt;advice&lt;/script&gt;", reviewArticle.InnerHtml);
        Assert.Empty(reviewArticle.QuerySelectorAll("script, safe, b, a"));
        Assert.Empty(cut.FindAll("script"));
        Assert.DoesNotContain("advice", cut.Find("dl.meta").TextContent);
    }

    [Fact]
    public void Attempts_counts_distinct_feedback_pairs_and_keeps_each_entry_in_order()
    {
        var cut = RenderWith(d => d with
        {
            Feedback =
            [
                new AttemptFeedbackDto("review", 1, "review", "rejected", "Feedback summary", "Feedback details", [], 2),
                new AttemptFeedbackDto("implement", 1, "implement", "timeout", "Second entry", "", [], 2),
                new AttemptFeedbackDto("implement", 1, "implement", "exit-code", "Third entry", "", [], 3),
            ],
            Reviews =
            [
                Review(1, "rejected", "Task two", new ReviewFindingDto("must", "rule", "two.cs", 3, "Two problem", "Two fix")) with { Task = 2 },
                Review(1, "approved", "Task three", new ReviewFindingDto("should", null, null, null, "Three advice", null)) with { Task = 3 },
                Review(2, "approved", "Next attempt", new ReviewFindingDto("should", null, null, null, "Later advice", null)) with { Task = 2 },
                Review(1, "rejected", "Final panel", new ReviewFindingDto("must", null, null, null, "Final problem", null)),
            ],
        });
        Disclosure(cut, "attempts").Click();
        Disclosure(cut, "reviews").Click();

        var attempts = cut.Find("section.attempts");
        Assert.Contains("Feedback summary", attempts.TextContent);
        Assert.Contains("Feedback details", attempts.QuerySelector("details pre")!.TextContent);
        Assert.Contains("(2)", Disclosure(cut, "attempts").TextContent);
        Assert.Equal(new[] { "Feedback summary", "Second entry", "Third entry" },
            attempts.QuerySelectorAll(".attempt-summary").Select(c => c.TextContent.Trim()));
        Assert.Equal(3, attempts.QuerySelectorAll("article.attempt").Length);
        Assert.Empty(attempts.QuerySelectorAll("table"));
        Assert.DoesNotContain("Two problem", attempts.TextContent);
        Assert.DoesNotContain("Three advice", attempts.TextContent);
        Assert.DoesNotContain("Later advice", attempts.TextContent);
        Assert.DoesNotContain("Final problem", attempts.TextContent);
        var reviews = cut.Find("section.reviews");
        Assert.Contains("Two problem", reviews.TextContent);
        Assert.Contains("Three advice", reviews.TextContent);
        Assert.Contains("Later advice", reviews.TextContent);
        Assert.Contains("Final problem", reviews.TextContent);
        Assert.Equal(4, cut.FindAll(".reviews .review").Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Review_rejection_without_a_matching_review_preserves_details(bool includeNearMisses)
    {
        const string details = "First finding\nSecond finding";
        var cut = RenderWith(d => d with
        {
            Feedback =
            [
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Review rejected", details, [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "No details", "", [], 2),
            ],
            Reviews = includeNearMisses
                ? [Review(1, "rejected", "Other task") with { Task = 1 },
                   Review(2, "rejected", "Other attempt") with { Task = 2 },
                   Review(1, "rejected", "No task")]
                : [],
        });

        var cards = cut.FindAll("section.attempts article.attempt");
        Assert.Equal(2, cards.Count);
        Assert.Equal("Review rejected", cards[0].QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Equal(details, cards[0].QuerySelector("details pre")!.TextContent);
        Assert.Empty(cards[0].QuerySelectorAll("a"));
        Assert.Equal("No details", cards[1].QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Empty(cards[1].QuerySelectorAll("details, a"));
    }

    [Fact]
    public async Task Rejection_links_to_matching_article_and_opens_reviews_without_repeating_findings()
    {
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/runs/7");
        var cut = RenderWith(d => d with
        {
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", "Unique first problem\nUnique second problem", [], 2),
                new AttemptFeedbackDto("implement", 1, "implement", "exit-code", "Failed", "unchanged output", [], 2)],
            Reviews = [Review(1, "rejected", "Decoy") with { Task = 1, ExecutionId = 40 },
                Review(1, "rejected", "Target", new ReviewFindingDto("must", null, null, null, "Unique first problem", null),
                    new ReviewFindingDto("must", null, null, null, "Unique second problem", null)) with { Task = 2, ExecutionId = 41 },
                Review(1, "rejected", "Legacy", new ReviewFindingDto("must", "legacy-rule", "legacy.cs", 3, "Legacy problem", "Legacy fix"))],
        });
        await cut.InvokeAsync(() => Disclosure(cut, "attempts").Click());
        var cards = cut.FindAll(".attempt");
        Assert.Equal("Attempt 1 · implement · review-rejected", cards[0].QuerySelector(".attempt-head")!.TextContent.Trim());
        Assert.Equal("Rejected", cards[0].QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Empty(cards[0].QuerySelectorAll("details"));
        Assert.Equal("unchanged output", cards[1].QuerySelector("details pre")!.TextContent);
        Assert.Empty(cards[1].QuerySelectorAll("a"));
        var legacy = cut.FindAll(".reviews .review").Single(a => a.TextContent.Contains("Legacy problem"));
        Assert.False(legacy.HasAttribute("id"));
        Assert.Equal(new[] { "must", "", "legacy-rule", "legacy.cs:3", "Legacy problem", "Legacy fix" },
            legacy.QuerySelectorAll(".findings tbody td").Select(c => c.TextContent.Trim()));
        Assert.Equal(1, cut.Markup.Split("Unique first problem").Length - 1);
        Assert.Equal(1, cut.Markup.Split("Unique second problem").Length - 1);
        var link = cards[0].QuerySelector("a.review-link")!;
        var href = link.GetAttribute("href")!;
        var fragment = href[href.IndexOf('#')..];
        var target = cut.Find(fragment);
        Assert.Equal("ARTICLE", target.TagName);
        Assert.Contains("Target", target.QuerySelector(".review-summary")!.TextContent);
        Assert.DoesNotContain("Decoy", target.TextContent);
        Assert.Equal("false", Disclosure(cut, "reviews").GetAttribute("aria-expanded"));
        await cut.InvokeAsync(() => cut.Find(".attempt a.review-link").Click());
        Assert.Equal("true", Disclosure(cut, "reviews").GetAttribute("aria-expanded"));
        Assert.Null(cut.Find(fragment).Closest("[hidden]"));
        Assert.Equal("/runs/7", new Uri(navigation.Uri).AbsolutePath);
        Assert.Equal(fragment, new Uri(navigation.Uri).Fragment);
        Assert.Equal("true", Disclosure(cut, "attempts").GetAttribute("aria-expanded"));
        Assert.Equal("false", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task Older_feedback_prefers_the_only_rejection_over_a_later_approval()
    {
        var cut = RenderWith(d => d with
        {
            Reviews = [Review(1, "rejected", "Rejected review", new ReviewFindingDto("must", null, null, null, "Old unique finding", null)) with { Task = 2, ExecutionId = 41 },
                Review(1, "approved", "Later approval") with { Task = 2, ExecutionId = 42 }],
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", "Old unique finding", [], 2)],
        });
        var card = cut.Find(".attempt");
        Assert.Empty(card.QuerySelectorAll("details"));
        Assert.Equal(1, cut.Markup.Split("Old unique finding").Length - 1);
        var fragment = "#" + card.QuerySelector("a.review-link")!.GetAttribute("href")!.Split('#')[1];
        Assert.Contains("Rejected review", cut.Find(fragment).TextContent);
        await cut.InvokeAsync(() => cut.Find(".attempt a.review-link").Click());
        Assert.Equal("true", Disclosure(cut, "reviews").GetAttribute("aria-expanded"));
        Assert.Null(cut.Find(fragment).Closest("[hidden]"));
    }

    [Theory]
    [InlineData("R99-B1 [rule] file\nProblem: original finding", false)]
    [InlineData("R99-B1 [rule] file", true)]
    [InlineData("R99-B1 [custom\nrule] file\nProblem: original finding", true)]
    public void Missing_cited_execution_preserves_details(string details, bool includeApproval)
    {
        var cut = RenderWith(d => d with
        {
            Reviews = includeApproval
                ? [Review(1, "rejected", "Other review") with { Task = 2, ExecutionId = 42 },
                   Review(1, "approved", "Later approval") with { Task = 2, ExecutionId = 43 }]
                : [Review(1, "rejected", "Other review") with { Task = 2, ExecutionId = 42 }],
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", details, [], 2)],
        });
        var card = cut.Find(".attempt");
        Assert.Equal(details, card.QuerySelector("details pre")!.TextContent);
        Assert.Empty(card.QuerySelectorAll("a"));
    }

    [Theory]
    [InlineData("Original rejection details\nSecond line")]
    [InlineData("R43-B1 [rule] file\nProblem: original finding")]
    public void Approval_for_same_pair_does_not_replace_rejection_details(string details)
    {
        var cut = RenderWith(d => d with
        {
            Reviews = [Review(1, "approved", "Later approval") with { Task = 2, ExecutionId = 43 }],
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", details, [], 2)],
        });
        var card = cut.Find(".attempt");
        Assert.Equal("Rejected", card.QuerySelector(".attempt-summary")!.TextContent.Trim());
        Assert.Equal(details, card.QuerySelector("details pre")!.TextContent);
        Assert.Empty(card.QuerySelectorAll("a"));
    }

    [Fact]
    public void Legacy_prose_starting_with_checklist_token_links_to_only_rejection()
    {
        const string finding = "R99-B1 is still unresolved";
        var cut = RenderWith(d => d with
        {
            Reviews = [Review(1, "rejected", "Rejected review", new ReviewFindingDto("must", null, null, null, finding, null)) with { Task = 2, ExecutionId = 42 },
                Review(1, "approved", "Later approval") with { Task = 2, ExecutionId = 43 }],
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", finding, [], 2)],
        });
        var card = cut.Find(".attempt");
        Assert.Empty(card.QuerySelectorAll("details"));
        var fragment = "#" + card.QuerySelector("a.review-link")!.GetAttribute("href")!.Split('#')[1];
        Assert.Contains("Rejected review", cut.Find(fragment).TextContent);
        Assert.Equal(1, cut.Markup.Split(finding).Length - 1);
    }

    [Fact]
    public async Task Repeated_attempt_feedback_resolves_each_review_or_preserves_ambiguous_details()
    {
        var navigation = Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        navigation.NavigateTo("/runs/7");
        var cut = RenderWith(d => d with
        {
            Reviews = [Review(1, "rejected", "First review") with { Task = 2, ExecutionId = 41 },
                Review(1, "rejected", "Second review") with { Task = 2, ExecutionId = 42 }],
            Feedback = [new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "First", "R41-B1 [rule] file\nProblem: first", [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Second", "R42-B1 [rule] file\nProblem: second\nFix: quote the earlier finding:\nR41-B1 [rule] file.cs", [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Unknown", "Old details", [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Conflicting", "R41-B1 [rule] file\n\nR42-B1 [rule] file", [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Missing", "R99-B1 [rule] file", [], 2),
                new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Multiline criterion", "R42-B1 [rule] file\nCriterion: AC2\nR41-B1 [rule] file.cs\nProblem: second\nFix: repair", [], 2)],
        });
        await cut.InvokeAsync(() => Disclosure(cut, "attempts").Click());
        var cards = cut.FindAll(".attempt");
        for (var i = 0; i < 2; i++)
        {
            var link = cards[i].QuerySelector("a.review-link")!;
            var fragment = link.GetAttribute("href")!.Split('#')[1];
            Assert.Contains(i == 0 ? "First review" : "Second review", cut.Find("#" + fragment).TextContent);
            Assert.Empty(cards[i].QuerySelectorAll("details"));
            var index = i;
            await cut.InvokeAsync(() => cut.FindAll(".attempt")[index].QuerySelector("a.review-link")!.Click());
            Assert.Equal("true", Disclosure(cut, "reviews").GetAttribute("aria-expanded"));
            Assert.Null(cut.Find("#" + fragment).Closest("[hidden]"));
            cut.WaitForAssertion(() => Assert.Equal("#" + fragment, new Uri(navigation.Uri).Fragment));
        }
        Assert.Equal("Old details", cards[2].QuerySelector("details pre")!.TextContent);
        Assert.Equal("R41-B1 [rule] file\n\nR42-B1 [rule] file", cards[3].QuerySelector("details pre")!.TextContent);
        Assert.Equal("R99-B1 [rule] file", cards[4].QuerySelector("details pre")!.TextContent);
        Assert.All(cards.Skip(2).Take(3), card => Assert.Empty(card.QuerySelectorAll("a")));
        var multilineLink = cards[5].QuerySelector("a.review-link")!;
        Assert.Empty(cards[5].QuerySelectorAll("details"));
        var multilineFragment = "#" + multilineLink.GetAttribute("href")!.Split('#')[1];
        Assert.Contains("Second review", cut.Find(multilineFragment).TextContent);
        await cut.InvokeAsync(() => cut.FindAll(".attempt")[5].QuerySelector("a.review-link")!.Click());
        cut.WaitForAssertion(() => Assert.Equal(multilineFragment, new Uri(navigation.Uri).Fragment));
        Assert.Null(cut.Find(multilineFragment).Closest("[hidden]"));
    }

    [Fact]
    public void Linked_legacy_review_anchor_and_disclosures_survive_refresh_and_reset_on_navigation()
    {
        var run = Run(7);
        var other = Run(8);
        var legacy = Review(1, "rejected", "Legacy target") with { Task = 2, ExecutionId = 0 };
        var reviews = new List<ReviewDto> { legacy };
        var feedback = new AttemptFeedbackDto("implement", 1, "review", "review-rejected", "Rejected", "details", [], 2);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run, other]));
        _source.Details[7] = Detail(run) with { Reviews = reviews, Feedback = [feedback] };
        _source.Details[8] = Detail(other) with { Reviews = [legacy] };
        var cut = RenderDetail(7);
        cut.InvokeAsync(() => Disclosure(cut, "attempts").Click());
        var anchor = cut.Find(".review-link").GetAttribute("href")!.Split('#')[1];
        var field = typeof(RunDetail).GetField("_reviewArticles", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var index = field.GetValue(cut.Instance);
        cut.InvokeAsync(() => cut.Find(".review-link").Click());
        var changed = run with { ExecutionCount = 1 };
        _source.Details[7] = Detail(changed) with { Reviews = reviews, Feedback = [feedback] };
        _store.Apply(changed);
        var detailField = typeof(RunDetail).GetField("_detail", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        cut.WaitForAssertion(() => Assert.Equal(1, ((RunDetailDto)detailField.GetValue(cut.Instance)!).Run.ExecutionCount));
        Assert.Same(index, field.GetValue(cut.Instance));
        Assert.Equal("true", Disclosure(cut, "reviews").GetAttribute("aria-expanded"));
        Assert.Equal("true", Disclosure(cut, "attempts").GetAttribute("aria-expanded"));
        Assert.Equal("false", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
        changed = changed with { ExecutionCount = 2 };
        _source.Details[7] = Detail(changed) with { Reviews = [Review(1, "rejected", "Earlier") with { Task = 1 }, legacy], Feedback = [feedback] };
        _store.Apply(changed);
        cut.WaitForAssertion(() => Assert.Equal(2, cut.FindAll(".reviews .review").Count));
        Assert.Contains("Legacy target", cut.Find("#" + anchor).TextContent);
        Assert.EndsWith("#" + anchor, cut.Find(".review-link").GetAttribute("href"));
        cut.Render(p => p.Add(c => c.Id, 8));
        cut.WaitForAssertion(() => Assert.Equal("false", Disclosure(cut, "reviews").GetAttribute("aria-expanded")));
    }

    [Fact]
    public void Feedback_only_refresh_recomputes_targets_but_rerenders_reuse_them()
    {
        var run = Run(7);
        var reviews = new List<ReviewDto> { Review(1, "rejected", "First") with { Task = 2, ExecutionId = 41 }, Review(1, "rejected", "Second") with { Task = 2, ExecutionId = 42 } };
        AttemptFeedbackDto Feedback(long id) => new("implement", 1, "review", "review-rejected", "Rejected", $"R{id}-B1 [rule] file\nProblem: text", [], 2);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Details[7] = Detail(run) with { Reviews = reviews, Feedback = [Feedback(41)] };
        var cut = RenderDetail(7);
        var field = typeof(RunDetail).GetField("_feedbackTargets", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var original = field.GetValue(cut.Instance);
        var targets = Assert.IsType<Dictionary<AttemptFeedbackDto, string?>>(original);
        Assert.Same(ReferenceEqualityComparer.Instance, targets.Comparer);
        var key = Assert.Single(targets.Keys);
        Assert.False(targets.ContainsKey(key with { })); // Equal values must not hash or compare Details.
        cut.InvokeAsync(() => Disclosure(cut, "attempts").Click());
        Assert.Same(original, field.GetValue(cut.Instance));
        Assert.Contains("First", cut.Find("#" + cut.Find(".review-link").GetAttribute("href")!.Split('#')[1]).TextContent);
        var changed = run with { ExecutionCount = 1 };
        _source.Details[7] = Detail(changed) with { Reviews = reviews, Feedback = [Feedback(42)] };
        _store.Apply(changed);
        cut.WaitForAssertion(() => Assert.Contains("Second", cut.Find("#" + cut.Find(".review-link").GetAttribute("href")!.Split('#')[1]).TextContent));
        Assert.NotSame(original, field.GetValue(cut.Instance));
    }

    private sealed class BlockingReviews(ReviewDto review) : IReadOnlyList<ReviewDto>
    {
        public readonly ManualResetEventSlim Started = new();
        public readonly ManualResetEventSlim Release = new();
        public int Count => 1;
        public ReviewDto this[int index] => index == 0 ? review : throw new ArgumentOutOfRangeException(nameof(index));
        public IEnumerator<ReviewDto> GetEnumerator()
        {
            Started.Set();
            if (!Release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException("Review preparation was not released");
            yield return review;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void Disclosure_responds_while_replacement_review_index_is_preparing()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Reviews = [Review(1, "rejected", "Original") with { Task = 1 }] };
        var cut = RenderDetail(7);
        var replacement = new BlockingReviews(Review(1, "approved", "Replacement") with { Task = 2, ExecutionId = 0 });
        var changed = run with { ExecutionCount = 1 };
        _source.Detail = Detail(changed) with { Reviews = replacement };
        try
        {
            _store.Apply(changed);
            Assert.True(replacement.Started.Wait(TimeSpan.FromSeconds(10)), "Index preparation did not start");
            cut.InvokeAsync(() => Disclosure(cut, "snapshot").Click());
            Assert.Equal("true", Disclosure(cut, "snapshot").GetAttribute("aria-expanded"));
            Assert.Contains("Original", cut.Find("section.reviews").TextContent);
        }
        finally { replacement.Release.Set(); }
        cut.WaitForAssertion(() => Assert.Contains("Replacement", cut.Find("section.reviews").TextContent));
    }

    [Fact]
    public void Reviews_order_task_findings_without_creating_attempt_duplicates()
    {
        var finding = new ReviewFindingDto("must", null, null, null, "problem", null);
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2)],
            Reviews =
            [
                Review(1, "approved", "task two", finding) with { Task = 2 },
                Review(2, "approved", "task one attempt two", finding) with { Task = 1 },
                Review(1, "approved", "task one newer", finding) with { Task = 1, At = T0.AddMinutes(1) },
                Review(1, "approved", "final matching attempt", finding),
                Review(1, "approved", "task one older", finding) with { Task = 1 },
                Review(1, "approved", "no findings") with { Task = 1 },
            ],
        });

        Assert.Empty(cut.FindAll("section.attempts"));
        var reviews = cut.Find("section.reviews");
        Assert.Equal(new[] { "task one older", "no findings", "task one newer", "task one attempt two", "task two" },
            reviews.QuerySelectorAll("article.review:not(.final-review)").Select(a => a.QuerySelector(".review-summary")!.TextContent.Trim()));
        var final = cut.Find("section.reviews article.final-review");
        Assert.Equal("Final review approved", final.QuerySelector(".review-head")!.TextContent.Trim());
        Assert.Contains("final matching attempt", final.TextContent);
    }

    [Fact]
    public void Reviews_preserves_optional_finding_fields_without_inventing_values()
    {
        var cut = RenderWith(d => d with
        {
            Reviews = [Review(1, "approved", "Advisory",
                new ReviewFindingDto("should", null, null, null, "Consider tests", null),
                new ReviewFindingDto("should", null, "file.cs", null, "File advice", null)) with { Task = 2 }],
        });
        Disclosure(cut, "reviews").Click();
        var rows = cut.FindAll(".reviews .findings tbody tr");
        Assert.Equal(new[] { "should", "", "", "", "Consider tests", "" }, rows[0].QuerySelectorAll("td").Select(c => c.TextContent));
        Assert.Equal(new[] { "should", "", "", "file.cs", "File advice", "" }, rows[1].QuerySelectorAll("td").Select(c => c.TextContent));
        Assert.DoesNotContain("Criterion", cut.FindAll(".reviews .findings th").Select(c => c.TextContent));
        Assert.DoesNotContain("null", cut.Find(".reviews .review").TextContent);
    }

    [Fact]
    public void A_review_without_an_explicit_task_does_not_create_attempt_findings()
    {
        var cut = RenderWithReviews(Review(1, "rejected", "Unassigned review",
            new ReviewFindingDto("must", null, null, null, "Unassigned problem", null)));
        Assert.Empty(cut.FindAll("section.attempts"));
        Disclosure(cut, "reviews").Click();
        Assert.Contains("Unassigned problem", cut.Find("section.reviews").TextContent);
    }

    [Fact]
    public void Detail_lists_changed_files()
    {
        var run = RepoRun(7, "cfactory/run-7", "0123456789abcdef");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { ChangedFiles = ["src/a.cs", "src/<b>.cs"] };

        var cut = RenderDetail(7);

        Assert.Equal("Changed files (2)", cut.Find("[data-section=\"changed-files\"] h2").TextContent);
        var items = cut.FindAll("[data-section=\"changed-files\"] ul.file-list li");
        Assert.Equal(["src/a.cs", "src/<b>.cs"], items.Select(i => i.TextContent));
        Assert.Contains("src/&lt;b&gt;.cs", cut.Markup);
    }

    [Fact]
    public void Detail_reloads_when_the_run_gains_a_commit()
    {
        var before = RepoRun(7, "cfactory/run-7");
        var after = RepoRun(7, "cfactory/run-7", "0123456789abcdef");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [before]));
        _source.Detail = Detail(before);
        var cut = RenderDetail(7);
        Assert.Empty(cut.FindAll("[data-section=\"changed-files\"]"));

        _source.Detail = Detail(after) with { ChangedFiles = ["src/a.cs"] };
        _store.Apply(after);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-section=\"changed-files\"]")));
    }

    [Fact]
    public void Detail_reloads_when_an_execution_starts_or_ends()
    {
        static ExecutionDto Exec(long id, string stage, string state, int input) =>
            new(id, 7, stage, stage, "sonnet", state, T0, state == "Running" ? null : T0, input, 0, null);
        string[] States(IRenderedComponent<RunDetail> c) =>
            [.. c.FindAll("[data-section=\"executions\"] tbody tr").Select(r => r.Children[0].TextContent + ":" + r.Children[4].TextContent)];

        var started = RepoRun(7, "cfactory/run-7") with { ExecutionCount = 1 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [started]));
        _source.Detail = Detail(started) with { Executions = [Exec(1, "investigate", "Running", 0)] };
        var cut = RenderDetail(7);
        Assert.Equal(["investigate:Running"], States(cut));
        Assert.Empty(cut.FindAll("[data-section=\"specification\"]"));

        // The execution ended: same state, branch and commit, only the finished count moved.
        var ended = started with { FinishedExecutionCount = 1 };
        _source.Detail = Detail(ended) with { Executions = [Exec(1, "investigate", "Succeeded", 500)], Specification = Spec() };
        _store.Apply(ended);
        cut.WaitForAssertion(() => Assert.Equal(["investigate:Succeeded"], States(cut)));
        Assert.Single(cut.FindAll("[data-section=\"specification\"]"));

        // The next execution started: only the count moved.
        var next = ended with { ExecutionCount = 2 };
        _source.Detail = Detail(next) with
        {
            Executions = [Exec(1, "investigate", "Succeeded", 500), Exec(2, "implement", "Running", 0)], Specification = Spec(),
        };
        _store.Apply(next);
        cut.WaitForAssertion(() => Assert.Equal(["investigate:Succeeded", "implement:Running"], States(cut)));
    }

    [Fact]
    public void Detail_reloads_when_a_task_is_done()
    {
        var before = RepoRun(7, "cfactory/run-7") with { TaskCount = 3, TasksDone = 1 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [before]));
        _source.Detail = Detail(before);
        var cut = RenderDetail(7);
        Assert.Empty(cut.FindAll("[data-section=\"specification\"]"));

        // Same state, branch, commit and execution counts: only TasksDone moved.
        var after = before with { TasksDone = 2 };
        _source.Detail = Detail(after) with { Specification = Spec() };
        _store.Apply(after);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-section=\"specification\"]")));
    }

    [Fact]
    public void Detail_reloads_when_the_plan_changes_size()
    {
        var before = RepoRun(7, "cfactory/run-7") with { TaskCount = 3, TasksDone = 1 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [before]));
        _source.Detail = Detail(before);
        var cut = RenderDetail(7);
        Assert.Empty(cut.FindAll("[data-section=\"specification\"]"));

        // A re-plan: only TaskCount moved.
        var after = before with { TaskCount = 4 };
        _source.Detail = Detail(after) with { Specification = Spec() };
        _store.Apply(after);

        cut.WaitForAssertion(() => Assert.Single(cut.FindAll("[data-section=\"specification\"]")));
    }

    private static SpecificationDto Spec(string outcome = "clear") =>
        new(11, outcome, "Spec summary", [], [], [], T0, false);

    [Fact]
    public void A_run_without_a_specification_has_no_specification_block()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.Empty(cut.FindAll("[data-section=\"specification\"]"));
    }

    [Fact]
    public void The_specification_block_comes_before_the_reviews()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Specification = Spec(), Reviews = [Review(1, "approved", "ok")] };

        var cut = RenderDetail(7);

        var sections = cut.FindAll("section[data-section]").Select(s => s.GetAttribute("data-section")).ToArray();
        Assert.Contains("specification", sections);
        Assert.True(Array.IndexOf(sections, "specification") < Array.IndexOf(sections, "reviews"));
    }

    private static ExecutionDto Execution(long id, string stage, string model, int input, int output) =>
        new(id, 7, stage, stage, model, "Succeeded", T0, T0.AddMinutes(1), input, output, null);

    [Fact]
    public void A_run_without_executions_has_no_executions_block()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        Assert.Empty(cut.FindAll("[data-section=\"executions\"]"));
    }

    [Fact]
    public void The_executions_block_shows_investigate_before_implement_and_comes_before_the_specification()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Executions = [Execution(2, "implement", "opus", 9000, 800), Execution(1, "investigate", "sonnet", 1200, 340)],
            Specification = Spec(),
        };

        var cut = RenderDetail(7);

        var stages = cut.FindAll("[data-section=\"executions\"] tbody tr td:first-child").Select(c => c.TextContent.Trim());
        Assert.Equal(["investigate", "implement"], stages);
        var sections = cut.FindAll("section[data-section]").Select(s => s.GetAttribute("data-section")).ToArray();
        Assert.Equal(Array.IndexOf(sections, "specification") - 1, Array.IndexOf(sections, "executions"));
    }

    [Fact]
    public void A_needs_clarification_run_shows_its_reason_without_calling_it_a_failure()
    {
        var run = Run(7, "NeedsClarification", "Two blocking gaps.");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(7);

        var reason = cut.Find("p.failure").TextContent;
        Assert.Contains("Reason:", reason);
        Assert.DoesNotContain("Failure reason", reason);
        Assert.Contains("Two blocking gaps.", reason);
        Assert.Equal("Needs clarification", cut.Find(".run-header .state").TextContent.Trim());

        var failed = Run(8, "Failed", "boom");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [failed]));
        _source.Detail = Detail(failed);
        Assert.Contains("Failure reason:", RenderDetail(8).Find("p.failure").TextContent);
    }

    [Fact]
    public void A_proceed_run_links_to_the_run_it_proceeds_from()
    {
        var run = Run(9) with { ProceedsFrom = 4 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);

        var cut = RenderDetail(9);

        var link = cut.Find("a.proceeds-from");
        Assert.Equal("Proceeds from run #4", link.TextContent.Trim());
        Assert.Equal("/runs/4", link.GetAttribute("href"));

        var plain = Run(10);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [plain]));
        _source.Detail = Detail(plain);
        Assert.Empty(RenderDetail(10).FindAll("a.proceeds-from"));
    }

    [Fact]
    public void A_finding_shows_its_criterion()
    {
        var cut = RenderWithReviews(Review(1, "rejected", "s",
            new ReviewFindingDto("must", null, null, null, "Wrong status.", null, "AC2"),
            new ReviewFindingDto("should", null, null, null, "Other.", null)));

        Assert.Equal(["Severity", "History", "Rule", "Location", "Criterion", "Problem", "Fix"], cut.FindAll(".findings th").Select(h => h.TextContent));
        Assert.Equal("AC2", cut.Find("tr.finding-must td:nth-child(5)").TextContent.Trim());

        var without = RenderWithReviews(Review(1, "rejected", "s", new ReviewFindingDto("must", null, null, null, "p", null)));
        Assert.DoesNotContain("Criterion", without.FindAll(".findings th").Select(h => h.TextContent));
    }

    private static ReviewDto Review(int attempt, string outcome, string summary, params ReviewFindingDto[] findings) =>
        new(attempt, 100 + attempt, outcome, summary, ["server/grpc"], findings, T0);

    private IRenderedComponent<RunDetail> RenderWithReviews(params ReviewDto[] reviews)
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Reviews = reviews };
        return RenderDetail(7);
    }

    [Fact]
    public void Reviews_block_is_absent_without_reviews()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run);
        Assert.Empty(RenderDetail(7).FindAll("[data-section=\"reviews\"]"));

        var empty = RenderWithReviews();
        Assert.Empty(empty.FindAll("[data-section=\"reviews\"]"));
        Assert.DoesNotContain("Reviews", empty.Markup);
    }

    [Fact]
    public void A_review_shows_attempt_outcome_and_summary()
    {
        var cut = RenderWithReviews(Review(1, "rejected", "Renumbered a field.",
            new ReviewFindingDto("must", "server/grpc", "src/Api/orders.proto", 42, "Field 7 was renumbered.", "Restore 7.")));

        Assert.Equal("Reviews", cut.Find("[data-section=\"reviews\"] h2").TextContent);
        var review = cut.Find(".review");
        Assert.Contains("Attempt 1", review.QuerySelector(".review-head")!.TextContent);
        Assert.Equal("rejected", review.QuerySelector(".review-outcome")!.TextContent.Trim());
        Assert.Contains("Renumbered a field.", review.QuerySelector(".review-summary")!.TextContent);
    }

    [Fact]
    public void Findings_show_severity_rule_location_problem_and_fix()
    {
        var cut = RenderWithReviews(Review(1, "rejected", "s",
            new ReviewFindingDto("must", "server/grpc", "src/Api/orders.proto", 42, "Field 7 was renumbered.", "Restore 7.")));

        Assert.Equal(["Severity", "History", "Rule", "Location", "Problem", "Fix"], cut.FindAll(".findings th").Select(h => h.TextContent));
        var row = cut.Find("tr.finding-must");
        Assert.Equal(["must", "", "server/grpc", "src/Api/orders.proto:42", "Field 7 was renumbered.", "Restore 7."],
            row.QuerySelectorAll("td").Select(c => c.TextContent.Trim()));
    }

    [Fact]
    public void A_finding_without_rule_file_line_or_fix_renders()
    {
        var cut = RenderWithReviews(Review(1, "approved", "s",
            new ReviewFindingDto("should", null, null, null, "Consider a test.", null)));

        var row = cut.Find("tr.finding-should");
        var cells = row.QuerySelectorAll("td").Select(c => c.TextContent.Trim()).ToArray();
        Assert.Equal(["should", "", "", "", "Consider a test.", ""], cells);
        Assert.DoesNotContain("null", row.TextContent);
        Assert.DoesNotContain(":", row.TextContent);
    }

    [Fact]
    public void A_finding_with_a_file_but_no_line_shows_the_file_only()
    {
        var cut = RenderWithReviews(Review(1, "approved", "s",
            new ReviewFindingDto("should", null, "src/a.cs", null, "p", null)));

        Assert.Equal("src/a.cs", cut.Find("tr.finding-should td:nth-child(4)").TextContent.Trim());
    }

    [Fact]
    public void An_approved_review_without_findings_shows_no_table()
    {
        var cut = RenderWithReviews(Review(1, "approved", "All good."));

        Assert.Equal("approved", cut.Find(".review-outcome").TextContent.Trim());
        Assert.Contains("All good.", cut.Find(".review").TextContent);
        Assert.Empty(cut.FindAll(".review table"));
    }

    [Fact]
    public void Reviews_are_listed_oldest_first()
    {
        var cut = RenderWithReviews(Review(2, "approved", "second"), Review(1, "rejected", "first"));

        var heads = cut.FindAll(".review .review-head").Select(h => h.TextContent).ToArray();
        Assert.Contains("Attempt 1", heads[0]);
        Assert.Contains("Attempt 2", heads[1]);
    }

    [Fact]
    public void Problem_text_is_rendered_as_text_not_markup()
    {
        var cut = RenderWithReviews(Review(1, "rejected", "s",
            new ReviewFindingDto("must", null, null, null, "<script>x</script>", null)));

        Assert.Contains("&lt;script&gt;x&lt;/script&gt;", cut.Markup);
        Assert.DoesNotContain("<script>x", cut.Markup);
    }

    [Fact]
    public void The_reviews_block_sits_between_attempts_and_changed_files()
    {
        var run = RepoRun(7, "cfactory/run-7", "0123456789abcdef");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            ChangedFiles = ["a.cs"],
            Feedback = [new AttemptFeedbackDto("implement", 1, "implement", "no-changes", "x", "", [])],
            Reviews = [Review(1, "approved", "ok")],
        };

        var sections = RenderDetail(7).FindAll("section[data-section]").Select(s => s.GetAttribute("data-section")!).ToArray();

        Assert.Equal(["attempts", "reviews", "changed-files"], sections);
    }

    [Fact]
    public void Two_running_executions_of_one_run_render_the_output_of_both()
    {
        var run = RepoRun(7, "cfactory/run-7");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "implement line", exec: 1), Out(0, "review line", exec: 2));
        var cut = RenderDetail(7);

        Assert.Equal(["implement line", "review line"], Lines(cut));
        _store.Append(7, Out(1, "review again", exec: 2));
        cut.WaitForAssertion(() => Assert.Equal(["implement line", "review line", "review again"], Lines(cut)));
    }

    [Fact]
    public void Evidence_block_is_shown_with_evidence_and_absent_without()
    {
        var run = Run(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var evidence = new EvidenceDto(
            [new EvidenceCriterionDto("AC1", "Text", "test", "not met", "why", [])],
            [new VerifyResultDto("build", true, 0, 1000)]);
        _source.Detail = Detail(run) with { Evidence = evidence };

        var cut = RenderDetail(7);

        Assert.Single(cut.FindAll("[data-section=evidence]"));
        Assert.Single(cut.FindAll("tr.evidence-not-met"));

        _source.Detail = Detail(run);
        var without = RenderDetail(7);
        Assert.Empty(without.FindAll("[data-section=evidence]"));
    }

    private static RunDto ActRun(string state, bool repo = true, bool worktree = false, long? pr = null) =>
        Run(7, state) with { Repo = repo ? "cfactory" : null, HasWorktree = worktree, PullRequestId = pr };

    private IRenderedComponent<RunDetail> RenderActions(RunDto run, RecoveryCandidateDto? recovery = null)
    {
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Recovery = recovery };
        var cut = RenderDetail(7);
        // The snapshot parses in the background. Let its render settle before
        // locating action buttons, so bUnit does not dispatch to a stale DOM node.
        cut.WaitForAssertion(() => Assert.Equal("snapshot", cut.Find(".snapshot p").TextContent));
        return cut;
    }

    private static string[] Buttons(IRenderedComponent<RunDetail> cut) =>
        [.. cut.FindAll(".action-button").Select(b => b.ClassList.First(c => c != "action-button").Substring(7))];

    [Theory]
    [InlineData("Queued", true, false, null, "stop,hold")]
    [InlineData("Running", true, false, null, "stop")]
    [InlineData("Paused", true, false, null, "stop,resume")]
    [InlineData("NeedsClarification", true, false, null, "proceed")]
    [InlineData("NeedsClarification", true, true, null, "proceed,clean")]
    [InlineData("Succeeded", true, false, null, "pull-request")]
    [InlineData("Succeeded", true, true, null, "clean,pull-request")]
    [InlineData("Succeeded", true, true, 5L, "clean")]
    [InlineData("Succeeded", false, true, null, "")]
    [InlineData("Failed", true, true, null, "clean,retry")]
    [InlineData("Failed", true, false, null, "")]
    [InlineData("Failed", false, true, null, "")]
    [InlineData("Stopped", true, true, null, "clean,retry")]
    [InlineData("Stopped", true, false, null, "")]
    public void Buttons_are_shown_only_when_allowed(string state, bool repo, bool worktree, long? pr, string expected)
    {
        var cut = RenderActions(ActRun(state, repo, worktree, pr));

        var want = expected.Length == 0 ? [] : expected.Split(',');
        Assert.Equal(want.OrderBy(x => x), Buttons(cut).OrderBy(x => x));
    }

    [Fact]
    public void Queued_run_switches_between_hold_and_unhold_with_live_updates()
    {
        var queued = ActRun("Queued");
        var cut = RenderActions(queued);
        cut.Find(".action-hold").Click();
        Assert.Equal(["hold:7"], _actions.Calls);

        _store.Apply(queued with { IsHeld = true });
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".action-hold"));
            Assert.Equal("Queued (held)", cut.Find(".state-queued").TextContent);
            Assert.Contains("stop", Buttons(cut));
        });
        cut.Find(".action-unhold").Click();
        Assert.Equal(["hold:7", "unhold:7"], _actions.Calls);

        _store.Apply(queued);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("hold", Buttons(cut));
            Assert.DoesNotContain("unhold", Buttons(cut));
            Assert.Equal("Queued", cut.Find(".state-queued").TextContent);
        });
    }

    [Fact]
    public void Buttons_update_when_the_run_changes()
    {
        var cut = RenderActions(ActRun("Running"));
        Assert.Equal(["stop"], Buttons(cut));

        _store.Apply(ActRun("Succeeded", worktree: true));

        cut.WaitForAssertion(() => Assert.Equal(["clean", "pull-request"], Buttons(cut).OrderBy(x => x)));
    }

    [Fact]
    public void Retry_button_and_note_field_appear_and_disappear_on_RunChanged()
    {
        var cut = RenderActions(ActRun("Running", worktree: true));
        Assert.Empty(cut.FindAll(".retry-note"));

        _store.Apply(ActRun("Failed", worktree: true));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("retry", Buttons(cut));
            Assert.Single(cut.FindAll(".retry-note"));
        });

        _store.Apply(ActRun("Queued", worktree: true));
        cut.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("retry", Buttons(cut));
            Assert.Empty(cut.FindAll(".retry-note"));
        });
    }

    [Fact]
    public void Task_clarification_only_allows_source_bound_resume_with_a_note()
    {
        var source = new RecoverySourceDto(1, 7, 2675);
        var cut = RenderActions(ActRun("NeedsClarification", worktree: true), new(source, true));
        Assert.Equal("resume-task", Assert.Single(Buttons(cut)));
        Assert.True(cut.Find(".action-resume-task").HasAttribute("disabled"));
        cut.Find(".retry-note").Input("  clarify the boundary  ");
        cut.Find(".action-resume-task").Click();
        Assert.Equal(new RetryRequest("clarify the boundary", "resume", source), Assert.Single(_actions.Retries));
    }

    [Theory]
    [InlineData("resume-task", "resume")]
    [InlineData("retry", "clean")]
    public void Recovery_actions_prefer_resume_and_send_the_selected_source_and_note(string button, string mode)
    {
        var source = new RecoverySourceDto(2, 4, 99);
        var cut = RenderActions(ActRun("Failed", worktree: true), new(source, true));
        Assert.Equal("resume-task", Buttons(cut)[0]);
        Assert.Contains("Resume failed task", cut.Find(".action-resume-task").TextContent);
        Assert.Contains("Restart cleanly", cut.Find(".action-retry").TextContent);
        Assert.Empty(_actions.Calls);
        var gate = new TaskCompletionSource<RunActionResultDto>();
        _actions.Pending = gate.Task;
        cut.Find(".retry-note").Input("  check this case  ");
        cut.Find(".action-" + button).Click();
        Assert.Equal(new RetryRequest("check this case", mode, source), Assert.Single(_actions.Retries));
        Assert.All(cut.FindAll(".action-button"), b => Assert.True(b.HasAttribute("disabled")));
        gate.SetResult(new(false, "Checkpoint is stale; no files were reset."));
        cut.WaitForAssertion(() => Assert.Contains("Checkpoint is stale", cut.Find(".action-error").TextContent));
    }

    [Theory]
    [InlineData("handoff", "handoff", null)]
    [InlineData("retry", "clean", "discard these edits")]
    public void Handoff_candidate_shows_the_source_and_risks_and_offers_only_handoff_or_clean_retry(string button, string mode, string? note)
    {
        var source = new RecoverySourceDto(2, 4, 99);
        var cut = RenderActions(ActRun("Failed", worktree: true), new(source, false, new("tree-id", "content-id")));
        var text = cut.Find(".handoff-candidate").TextContent;
        Assert.Contains("Run #7", text);
        Assert.Contains("plan 2", text);
        Assert.Contains("task 4", text);
        Assert.Contains("failed execution #99", text);
        Assert.Contains("tree-id", text);
        Assert.Contains("content-id", text);
        Assert.Contains("read-only", text);
        Assert.Contains("fresh checks and independent review", text);
        Assert.Contains("discards uncommitted changes", text);
        Assert.Contains("Recover handoff only", cut.Find(".action-handoff").TextContent);
        Assert.Contains("Restart cleanly", cut.Find(".action-retry").TextContent);
        Assert.Empty(cut.FindAll(".action-resume-task"));
        Assert.Empty(_actions.Calls);

        if (note is not null) cut.Find(".retry-note").Input(note);
        cut.Find(".action-" + button).Click();
        Assert.Equal(["retry:7"], _actions.Calls);
        Assert.Equal(new RetryRequest(note, mode, source), Assert.Single(_actions.Retries));
    }

    [Fact]
    public void Without_a_checkpoint_only_clean_recovery_is_offered_and_disconnect_disables_it()
    {
        var cut = RenderActions(ActRun("Failed", worktree: true), new(new(1, 2, 3), false));
        Assert.Empty(cut.FindAll(".action-resume-task"));
        Assert.Contains("Restart cleanly", cut.Find(".action-retry").TextContent);
        _store.SetDisconnected("c1");
        cut.WaitForAssertion(() => Assert.True(cut.Find(".action-retry").HasAttribute("disabled")));
        cut.Find(".action-retry").Click();
        Assert.Empty(_actions.Retries);
    }

    [Fact]
    public void Retry_runs_at_once_with_the_trimmed_note_and_shows_the_result()
    {
        var cut = RenderActions(ActRun("Failed", worktree: true));
        var gate = new TaskCompletionSource<RunActionResultDto>();
        _actions.Pending = gate.Task;
        cut.Find(".retry-note").Input("  try again  ");

        cut.Find(".action-retry").Click();

        Assert.Empty(cut.FindAll(".action-confirm"));
        Assert.Equal(["retry:7"], _actions.Calls);
        Assert.Equal("try again", _actions.Retries[0].Note);
        var button = cut.Find(".action-retry");
        Assert.True(button.HasAttribute("disabled"));
        Assert.Contains("Retrying", button.TextContent);

        gate.SetResult(new RunActionResultDto(true, "Retrying run #7."));
        cut.WaitForAssertion(() => Assert.Contains("Retrying run #7.", cut.Find(".action-result").TextContent));
    }

    [Fact]
    public void Retry_passes_no_note_when_the_field_is_blank_and_shows_a_refusal()
    {
        var cut = RenderActions(ActRun("Stopped", worktree: true));
        _actions.Result = new RunActionResultDto(false, "Run #7 cannot be retried.");
        cut.Find(".retry-note").Input("   ");

        cut.Find(".action-retry").Click();

        Assert.Null(_actions.Retries[0].Note);
        Assert.Contains("action-error", cut.Find(".action-result").ClassList);
    }

    [Fact]
    public void Retry_is_disabled_when_the_factory_is_not_connected()
    {
        var run = ActRun("Failed", worktree: true);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _store.SetDisconnected("c1");

        var cut = RenderDetail(7);

        Assert.True(cut.Find(".action-retry").HasAttribute("disabled"));
        Assert.Contains("Factory not connected", cut.Find(".action-note").TextContent);
        cut.Find(".action-retry").Click();
        Assert.Empty(_actions.Calls);
    }

    [Fact]
    public void Clean_still_asks_for_confirmation_next_to_Retry()
    {
        var cut = RenderActions(ActRun("Failed", worktree: true));

        cut.Find(".action-clean").Click();

        Assert.NotEmpty(cut.FindAll(".action-confirm"));
        Assert.Empty(_actions.Calls);
        Assert.Contains("retry", Buttons(cut));
    }

    [Fact]
    public void A_retry_execution_and_its_system_line_are_shown()
    {
        var run = ActRun("Running", worktree: true);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "retry: 2 task(s) to run again. Note: go", "system")) with
        {
            Executions = [new ExecutionDto(1, 7, "retry", "factory", "", "Succeeded", T0, T0, 0, 0, null, 1)]
        };

        var cut = RenderDetail(7);
        Expand(cut);

        Assert.Contains(cut.FindAll("table.exec-table tbody tr"), r => r.TextContent.Contains("retry"));
        Assert.Contains("retry: 2 task(s) to run again. Note: go", cut.Find(".line-system").TextContent);
    }

    [Fact]
    public void Resume_and_proceed_run_on_the_first_click()
    {
        var cut = RenderActions(ActRun("Paused"));
        cut.Find(".action-resume").Click();
        Assert.Equal(["resume:7"], _actions.Calls);

        var cut2 = RenderActions(ActRun("NeedsClarification"));
        cut2.Find(".action-proceed").Click();
        Assert.Equal(["resume:7", "proceed:7"], _actions.Calls);
    }

    [Theory]
    [InlineData("Running", false, null, "stop", "stop", "ends")]
    [InlineData("Failed", true, null, "clean", "clean", "branch is kept")]
    [InlineData("Succeeded", false, null, "pull-request", "pull-request", "pushed to origin")]
    public void Confirmed_actions_wait_for_confirm_and_cancel_sends_nothing(string state, bool worktree, long? pr, string key, string call, string text)
    {
        var cut = RenderActions(ActRun(state, worktree: worktree, pr: pr));

        cut.Find($".action-{key}").Click();
        Assert.Empty(_actions.Calls);
        Assert.Contains(text, cut.Find(".action-confirm-text").TextContent);

        cut.Find(".action-confirm-no").Click();
        Assert.Empty(_actions.Calls);
        Assert.Empty(cut.FindAll(".action-confirm"));

        cut.Find($".action-{key}").Click();
        cut.Find(".action-confirm-yes").Click();
        Assert.Single(_actions.Calls);
        Assert.StartsWith(call, _actions.Calls[0]);
    }

    [Fact]
    public void Pull_request_confirmation_names_origin_and_draft_pull_request()
    {
        var cut = RenderActions(ActRun("Succeeded"));
        cut.Find(".action-pull-request").Click();
        var text = cut.Find(".action-confirm-text").TextContent;
        Assert.Contains("origin", text);
        Assert.Contains("draft pull request", text);
        Assert.Contains("Azure DevOps", text);
    }

    [Fact]
    public void A_running_action_disables_its_button_and_is_sent_once()
    {
        var cut = RenderActions(ActRun("Paused"));
        var gate = new TaskCompletionSource<RunActionResultDto>();
        _actions.Pending = gate.Task;

        cut.Find(".action-resume").Click();

        var button = cut.Find(".action-resume");
        Assert.True(button.HasAttribute("disabled"));
        Assert.Contains("Resuming", button.TextContent);
        button.Click();
        Assert.Single(_actions.Calls);

        gate.SetResult(new RunActionResultDto(true, "Resuming run #7."));
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Resuming run #7.", cut.Find(".action-result").TextContent);
            Assert.False(cut.Find(".action-resume").HasAttribute("disabled"));
        });
    }

    [Fact]
    public void A_refusal_is_shown_as_an_error()
    {
        var cut = RenderActions(ActRun("Paused"));
        _actions.Result = new RunActionResultDto(false, "Run #7 is not paused.");

        cut.Find(".action-resume").Click();

        var result = cut.Find(".action-result");
        Assert.Contains("Run #7 is not paused.", result.TextContent);
        Assert.Contains("action-error", result.ClassList);
    }

    [Fact]
    public void Open_pull_request_shows_the_url_as_a_link()
    {
        var cut = RenderActions(ActRun("Succeeded"));
        _actions.Result = new RunActionResultDto(true, "Opened draft pull request #3.", "https://dev.azure.com/o/p/_git/r/pullrequest/3");

        cut.Find(".action-pull-request").Click();
        cut.Find(".action-confirm-yes").Click();

        var link = cut.Find("a.action-pr-link");
        Assert.Equal("https://dev.azure.com/o/p/_git/r/pullrequest/3", link.GetAttribute("href"));
        Assert.Contains("Opened draft pull request #3.", cut.Find(".action-result").TextContent);
    }

    [Fact]
    public void A_blocked_run_shows_stop_and_unblock_but_not_clean_retry_or_pull_request()
    {
        var cut = RenderActions(ActRun("Blocked", true, true) with { BlockedOn = ["serverAPI"] });

        Assert.Equal(["stop", "unblock"], Buttons(cut).OrderBy(x => x));
        Assert.Single(cut.FindAll(".unblock-note-field"));
        Assert.Contains("waits for serverAPI", cut.Find(".run-header .run-waits").TextContent);
    }

    [Fact]
    public void Other_states_have_no_unblock_button_or_note_field()
    {
        var cut = RenderActions(ActRun("Stopped", true, true));

        Assert.DoesNotContain("unblock", Buttons(cut));
        Assert.Empty(cut.FindAll(".unblock-note-field"));
    }

    [Fact]
    public void Unblock_runs_without_confirmation_sends_the_trimmed_note_and_clears_the_field()
    {
        var cut = RenderActions(ActRun("Blocked", true, true));
        cut.Find(".unblock-note-field").Input("  package is out  ");

        cut.Find(".action-unblock").Click();

        cut.WaitForAssertion(() => Assert.Equal(["unblock:7"], _actions.Calls));
        Assert.Empty(cut.FindAll(".action-confirm"));
        Assert.Equal("package is out", Assert.Single(_actions.Unblocks).Note);
        cut.WaitForAssertion(() => Assert.Equal("", cut.Find(".unblock-note-field").GetAttribute("value") ?? ""));
    }

    [Fact]
    public void Unblock_with_a_blank_note_sends_null()
    {
        var cut = RenderActions(ActRun("Blocked", true, true));
        cut.Find(".unblock-note-field").Input("   ");

        cut.Find(".action-unblock").Click();

        cut.WaitForAssertion(() => Assert.Null(Assert.Single(_actions.Unblocks).Note));
    }

    [Fact]
    public void Unblocks_are_listed_with_their_notes()
    {
        var run = Run(7, "Queued");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Unblocks = [new UnblockDto("it is out", T0), new UnblockDto(null, T0.AddHours(1))] };

        var cut = RenderDetail(7);

        var items = cut.FindAll("[data-section=unblocks] li");
        Assert.Equal(2, items.Count);
        Assert.Contains("it is out", items[0].TextContent);
        Assert.Contains("no note", items[1].TextContent);
    }

    [Fact]
    public void Successful_run_keeps_the_failed_attempt_and_escaped_flaky_warning_visible()
    {
        var run = Run(7, "Succeeded");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            FinalVerificationRetries = [new("candidate-1", 258, 261, "Succeeded", ["N.<script>"], [], ["N.<script>"])]
        };
        var cut = RenderDetail(7);
        var retry = cut.Find(".verification-retry");
        Assert.Contains("#258 failed", retry.TextContent);
        Assert.Contains("#261: Succeeded", retry.TextContent);
        Assert.Contains("N.<script>", cut.Find(".flaky-warning").TextContent);
        Assert.Empty(cut.FindAll(".verification-retry script"));
        _source.Detail = Detail(run);
        Assert.Empty(RenderDetail(7).FindAll(".verification-retry"));
    }

    [Fact]
    public void Final_run_failures_line_shows_the_three_counts_only_when_misses_were_recorded()
    {
        var run = Run(7, "Failed");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { FinalRunMisses = new FinalRunMissesDto(1, 2, 3) };

        Assert.Equal("Final-run failures: 1 selected, 2 trimmed, 3 unselected", RenderDetail(7).Find(".final-run-misses").TextContent);

        _source.Detail = Detail(run);
        Assert.Empty(RenderDetail(7).FindAll(".final-run-misses"));
    }

    [Fact]
    public void A_state_change_from_Blocked_to_Queued_reloads_the_detail()
    {
        var blocked = Run(7, "Blocked") with { BlockedOn = ["serverAPI"] };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [blocked]));
        _source.Detail = Detail(blocked);
        var cut = RenderDetail(7);
        Assert.Contains("Blocked", cut.Find(".run-header .state").TextContent);

        var queued = Run(7, "Queued");
        _source.Detail = Detail(queued) with { Unblocks = [new UnblockDto("n", T0)] };
        _store.Apply(queued);

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Queued", cut.Find(".run-header .state").TextContent);
            Assert.Single(cut.FindAll("[data-section=unblocks] li"));
        });
    }

    [Fact]
    public void Buttons_are_disabled_with_a_reason_when_the_factory_is_not_connected()
    {
        var run = ActRun("Paused");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _store.SetDisconnected("c1");

        var cut = RenderDetail(7);

        Assert.All(cut.FindAll(".action-button"), b => Assert.True(b.HasAttribute("disabled")));
        Assert.NotEmpty(cut.FindAll(".action-button"));
        Assert.Contains("Factory not connected", cut.Find(".action-note").TextContent);
        cut.Find(".action-resume").Click();
        Assert.Empty(_actions.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Metadata_and_progress_remain_outside_disclosures_before_and_after_updates(bool repository)
    {
        var run = Run(7) with
        {
            Repo = repository ? "repo" : null, HostingProvider = "github",
            Branch = "branch", CommitSha = "abcdef0123456789", PullRequestId = 12,
            PullRequestUrl = "https://github.com/o/r/pull/12"
        };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { WorktreePath = "worktree" };
        var cut = RenderDetail(7);

        void AssertMetadata()
        {
            var meta = cut.Find("dl.meta");
            Assert.Null(meta.Closest("details"));
            Assert.Empty(meta.QuerySelectorAll("button, summary"));
            foreach (var label in new[] { "Source", "Snapshot", "Backend", "Model", "Tokens", "Time", "Worktree", "Progress" })
                Assert.Contains(label, meta.TextContent);
            Assert.Equal("https://github.com/o/r/pull/12", meta.QuerySelector("a.pull-request-link")!.GetAttribute("href"));
            if (repository)
            {
                foreach (var value in new[] { "Repository", "repo", "Hosting", "GitHub", "Branch", "branch", "Commit", "abcdef012345" })
                    Assert.Contains(value, meta.TextContent);
            }
            else Assert.DoesNotContain("Repository", meta.TextContent);
        }

        AssertMetadata();
        _store.Apply(run with { State = "Paused" });
        cut.WaitForAssertion(() => Assert.Equal("Paused", cut.Find(".progress-state").TextContent));
        AssertMetadata();
    }

    [Fact]
    public void Top_card_shows_current_plan_position_title_attempt_and_execution_elapsed()
    {
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(1), TaskOf(2, "Replaced"), TaskOf(4, "Running", 2), TaskOf(5, "Pending", 2)],
            Executions = [ExecOf(1, 4) with { State = "Running", FinishedAt = null, Attempt = 2 }]
        });
        var overview = cut.Find("dl.meta .run-progress");
        Assert.Contains("Task 2 of 3", overview.TextContent);
        Assert.Contains("task 4", overview.TextContent);
        Assert.Contains("Implementation / checks", overview.TextContent);
        Assert.Contains("Attempt 2", overview.TextContent);
        Assert.Contains("Execution elapsed:", overview.TextContent);
        Assert.DoesNotContain("coding", overview.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Task 4 of", overview.TextContent);
    }

    [Theory]
    [InlineData("investigate", "Investigation")]
    [InlineData("final-review", "Final review")]
    [InlineData("review:security#1", "Final review")]
    [InlineData("review", "Task review")]
    public void Top_card_renders_supported_task_and_non_task_activity(string stage, string label)
    {
        var task = stage == "review" ? 4 : (int?)null;
        var cut = RenderWith(d => d with
        {
            Tasks = [TaskOf(4, "Running")],
            Executions = [ExecOf(1, task) with { Stage = stage, State = "Running", FinishedAt = null }]
        });
        Assert.Equal(label, cut.Find(".progress-stage").TextContent);
        if (task is null) Assert.Empty(cut.FindAll(".progress-task"));
        else Assert.Contains("task 4", cut.Find(".progress-task").TextContent);
    }

    [Theory]
    [InlineData("Queued", "Queued")]
    [InlineData("Paused", "Paused")]
    [InlineData("Blocked", "Blocked")]
    [InlineData("ReviewFailed", "Review failed")]
    [InlineData("NeedsClarification", "Needs clarification")]
    [InlineData("Succeeded", "Succeeded")]
    [InlineData("Failed", "Failed")]
    [InlineData("Stopped", "Stopped")]
    public void Waiting_and_terminal_overviews_ignore_unfinished_executions_and_old_output(string state, string label)
    {
        var run = Run(7, state);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run, "s", Out(0, "implement", "system")) with
        {
            Tasks = [TaskOf(4, "Running")],
            Executions = [ExecOf(1, 4) with { State = "Running", FinishedAt = null }]
        };
        var cut = RenderDetail(7);
        Assert.Equal(label, cut.Find(".progress-state").TextContent);
        Assert.Empty(cut.FindAll(".progress-activity, .progress-duration"));
        _store.Append(7, Out(1, "still old output", "system"));
        cut.Render();
        Assert.Equal(label, cut.Find(".progress-state").TextContent.Trim());
        Assert.Empty(cut.FindAll(".run-progress .badge-running"));
        Assert.Empty(cut.FindAll(".progress-activity, .progress-duration"));
    }

    [Fact]
    public void Parallel_reviewer_badges_keep_explicit_outcomes_and_update_independently()
    {
        var run = Run(7) with { ExecutionCount = 4, FinishedExecutionCount = 2 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var security = ExecOf(1, null) with { Stage = "review:security#2", State = "Succeeded", FinishedAt = T0 };
        var acceptance = security with { Id = 2, Stage = "review:acceptance#2", State = "Running", FinishedAt = null };
        var quality = security with { Id = 3, Stage = "review:quality#2" };
        var unjudged = security with { Id = 4, Stage = "review:other#2" };
        var results = new ReviewerResultDto[]
        {
            new("security", null, 2, "fail", "private summary", 1,
                [new("f1", "must", "secret.cs", 1, "private finding prose", "private fix", "")], []),
            new("quality", null, 2, "error", "private error", 3, [], []),
            new("carried", null, 2, "passed-by-decision", "private decision", 99, [], [])
        };
        _source.Detail = Detail(run) with
        {
            Executions = [security, acceptance, quality, unjudged], Evidence = new([], [], results)
        };
        var cut = RenderDetail(7);
        Expand(cut);

        void AssertUnchanged()
        {
            var top = cut.Find("dl.meta .run-progress");
            Assert.Equal("security: Findings / fail", top.QuerySelector(".badge-fail")!.GetAttribute("aria-label"));
            Assert.Equal("quality: Error", top.QuerySelector(".badge-error")!.GetAttribute("aria-label"));
            Assert.Equal("carried: Passed by decision", top.QuerySelector(".badge-passed-by-decision")!.GetAttribute("aria-label"));
            Assert.Equal("other: Not judged", top.QuerySelector(".badge-unjudged")!.GetAttribute("aria-label"));
            Assert.DoesNotContain("private", top.TextContent);
            Assert.Equal(5, top.QuerySelectorAll(".progress-badge").Length);
            Assert.Null(top.QuerySelector(".badge-skipped"));
            Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
        }
        AssertUnchanged();
        Assert.Equal("acceptance: Running", cut.Find(".progress-badges .badge-running").GetAttribute("aria-label"));
        _store.Append(7, Out(1, "private finding prose", exec: 1));
        cut.WaitForAssertion(AssertUnchanged);

        var updated = run with { FinishedExecutionCount = 3 };
        _source.Detail = _source.Detail with
        {
            Run = updated,
            Executions = [security, acceptance with { State = "Succeeded", FinishedAt = T0.AddMinutes(1) }, quality, unjudged],
            Evidence = new([], [], [.. results, new("acceptance", null, 2, "pass", "private approval", 2, [], [])])
        };
        _store.Apply(updated);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("acceptance: Passed", cut.Find(".progress-badges .badge-pass").GetAttribute("aria-label"));
            Assert.Empty(cut.FindAll(".progress-badges .badge-running"));
            AssertUnchanged();
        });
    }

    [Fact]
    public void Top_card_shows_only_current_routing_skips_alongside_live_and_finished_reviewers()
    {
        var run = Run(7) with { ExecutionCount = 3, FinishedExecutionCount = 2 };
        var routing = ExecOf(1, null) with { Stage = "review-routing" };
        var quality = ExecOf(2, null) with { Stage = "review:code-quality#1" };
        var acceptance = ExecOf(3, null) with { Stage = "review:acceptance#1", State = "Running", FinishedAt = null };
        var first = new ReviewRoutingRoundDto(1,
            [new("ui", false, "No UI paths matched."), new("security", false, "No security paths matched."),
             new("code-quality", true, "Changed source."), new("acceptance", true, "Criteria present.")]);
        var evidence = new EvidenceDto([], [], [new("code-quality", null, 1, "pass", "done", 2, [], [])])
        {
            RoutingRounds = [first]
        };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Executions = [routing, quality, acceptance], Evidence = evidence };
        var cut = RenderDetail(7);

        string[] Badges(string selector = "") => cut.FindAll("dl.meta .run-progress .progress-badge" + selector)
            .Select(b => b.GetAttribute("aria-label")!).ToArray();
        Assert.Equal(4, Badges().Length);
        Assert.Equal(["ui: Not run (skipped)", "security: Not run (skipped)"], Badges(".badge-skipped"));
        Assert.Equal("acceptance: Running", Assert.Single(Badges(".badge-running")));
        Assert.Equal("code-quality: Passed", Assert.Single(Badges(".badge-pass")));
        Assert.Empty(Badges(".badge-passed-by-decision"));
        Assert.Empty(Badges(".badge-unjudged"));

        // The saved snapshot is enough to advance the card, even before a reviewer launches.
        var planned = run with { ExecutionCount = 4, FinishedExecutionCount = 4 };
        var next = new ReviewRoutingRoundDto(2, [new("ui", true, "Changed ui/App.xaml.")]);
        _source.Detail = Detail(planned) with
        {
            Executions = [routing, quality, acceptance with { State = "Succeeded", FinishedAt = T0 }, routing with { Id = 4 }],
            Evidence = evidence with { RoutingRounds = [first, next] }
        };
        _store.Apply(planned);
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("round 2 of 3", cut.Find(".review-panel h2").TextContent);
            Assert.Empty(Badges());
        });

        var running = planned with { ExecutionCount = 5 };
        _source.Detail = _source.Detail with
        {
            Run = running,
            Executions = [.. _source.Detail.Executions, acceptance with { Id = 5, Stage = "review:ui#2" }]
        };
        _store.Apply(running);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("ui: Running", Assert.Single(Badges()));
            Assert.Single(Badges(".badge-running"));
            Assert.Empty(Badges(".badge-skipped"));
        });
        Disclosure(cut, "review-panel").Click();
        Assert.Contains("No UI paths matched.", cut.Find(".review-panel .earlier-round").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Routing_plan_without_any_verdict_still_exposes_the_review_panel(bool hasSkip)
    {
        var cut = RenderWith(d => d with
        {
            Evidence = new EvidenceDto([], [])
            {
                RoutingRounds = [new(1, hasSkip ? [new("ui", false, "Only documentation changed.")] : [])]
            }
        });
        Assert.False(cut.Find(".run-panel-slot").HasAttribute("hidden"));
        Disclosure(cut, "review-panel").Click();
        Assert.Contains("round 1 of 3", cut.Find(".review-panel h2").TextContent);
        Assert.Empty(cut.FindAll(".review-panel .panel-summary, .review-panel .panel-item, .review-panel .panel-check"));
        if (hasSkip)
        {
            Assert.Equal("Not run (skipped)", cut.Find(".review-panel .badge-skipped").TextContent);
            Assert.Equal("Only documentation changed.", cut.Find(".review-panel .panel-routing-reason").TextContent);
            Assert.Equal("ui: Not run (skipped)", cut.Find(".run-progress .badge-skipped").GetAttribute("aria-label"));
        }
        else
        {
            Assert.Contains("No reviewers were configured", cut.Find(".review-panel .panel-routing-empty").TextContent);
            Assert.Empty(cut.FindAll(".run-progress .progress-badge"));
        }
    }

    [Fact]
    public void Progress_follows_execution_refresh_and_suppresses_activity_as_soon_as_run_pauses()
    {
        var before = Run(7) with { ExecutionCount = 1 };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [before]));
        var implement = ExecOf(1, 4) with { State = "Running", FinishedAt = null };
        _source.Detail = Detail(before) with { Tasks = [TaskOf(4, "Running")], Executions = [implement] };
        var cut = RenderDetail(7);
        Expand(cut);
        Assert.Equal("Implementation / checks", cut.Find(".progress-stage").TextContent);

        var reviewing = before with { ExecutionCount = 2 };
        _source.Detail = _source.Detail with
        {
            Run = reviewing,
            Executions = [implement, implement with { Id = 2, Stage = "review", StartedAt = T0.AddSeconds(1) }]
        };
        _store.Apply(reviewing);
        cut.WaitForAssertion(() => Assert.Equal("Task review", cut.Find(".progress-stage").TextContent));
        Assert.Single(cut.FindAll(".progress-activity"));
        Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));

        // The outstanding detail request must not keep an old execution active after a state notification.
        var gate = new TaskCompletionSource();
        _source.Gate = gate.Task;
        _store.Apply(reviewing with { State = "Paused" });
        cut.WaitForAssertion(() => Assert.Equal("Paused", cut.Find(".progress-state").TextContent));
        Assert.Empty(cut.FindAll(".progress-duration"));
        gate.SetResult();
    }

    [Fact]
    public void Missing_activity_data_is_explicit_and_progress_text_is_encoded()
    {
        var cut = RenderWith(d => d with { Tasks = null });
        Assert.Equal("Current activity unavailable", cut.Find(".progress-state").TextContent);
        var active = RenderWith(d => d with
        {
            Tasks = [TaskOf(4, "Running") with { Title = "<script>title</script>" }],
            Executions = [ExecOf(1, 4) with { State = "Running", FinishedAt = null }]
        });
        Assert.Empty(active.FindAll(".run-progress script"));
        Assert.Contains("<script>title</script>", active.Find(".progress-task").TextContent);
    }

    [Fact]
    public async Task Background_notifications_are_rendered_and_output_remains_encoded_and_followed()
    {
        var cut = RenderWith(d => d);
        Expand(cut);
        var follows = JSInterop.Invocations.Count(i => i.Identifier == "cfactoryLog.follow");
        Assert.True(follows > 0);

        await System.Threading.Tasks.Task.Run(() => _store.Append(7, Out(0, "<script>output</script>")));
        cut.WaitForAssertion(() =>
        {
            Assert.Equal("<script>output</script>", cut.Find(".output-log .text").TextContent);
            Assert.Empty(cut.FindAll(".output-log script"));
        });
        // WaitForAssertion observes render notifications, which precede OnAfterRenderAsync.
        // Drain the renderer before checking the post-render JS call: no further render is
        // required (or guaranteed) merely because that call has completed.
        await cut.InvokeAsync(() => { });
        Assert.True(JSInterop.Invocations.Count(i => i.Identifier == "cfactoryLog.follow") > follows);
        await System.Threading.Tasks.Task.Run(() => _store.Apply(Run(7, "Paused")));
        cut.WaitForAssertion(() => Assert.Equal("Paused", cut.Find(".progress-state").TextContent));
        Assert.Equal("true", cut.Find(".output-toggle").GetAttribute("aria-expanded"));
    }

    [Fact]
    public async Task Disposed_page_unsubscribes_and_does_not_consume_later_notifications()
    {
        var cut = RenderWith(d => d);
        var page = cut.Instance;

        // The store deliberately catches subscriber exceptions, so merely sending a
        // notification without an exception would not prove that disposal unsubscribed.
        Delegate[] Subscribers(string eventName) =>
            ((MulticastDelegate?)typeof(FactoryStateStore)
                .GetField(eventName, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .GetValue(_store))?.GetInvocationList() ?? [];

        foreach (var eventName in new[] { "Changed", "OutputAppended" })
            Assert.Contains(Subscribers(eventName), handler => ReferenceEquals(handler.Target, page));

        // bUnit's synchronous component disposal can return before the renderer has
        // completed removal. Await context disposal so this checks the actual Blazor
        // lifecycle cleanup, not a race with its queued disposal work.
        await DisposeAsync();

        foreach (var eventName in new[] { "Changed", "OutputAppended" })
            Assert.DoesNotContain(Subscribers(eventName), handler => ReferenceEquals(handler.Target, page));

        // Do not inspect cut.Markup after disposal: bUnit correctly rejects inspection
        // of a component which is no longer in its render tree.
        _store.Append(7, Out(0, "after disposal"));
        _store.Apply(Run(7, "Failed"));
    }

    private static AngleSharp.Dom.IElement Disclosure(IRenderedComponent<RunDetail> cut, string id) =>
        cut.Find($"[data-detail-section='{id}'] .detail-section-toggle");

    [Fact]
    public async Task Secondary_sections_start_collapsed_with_named_controls_and_retained_content()
    {
        Services.AddSingleton<IMetricsSource>(new FakeMetricsSource(SomeScorecard()));
        var run = RepoRun(7);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Tasks = [TaskOf(1), TaskOf(2)], Executions = [SomeExecution()], Specification = Spec(),
            TaskCompletion = [new(7, 1, "Task complete", "Observed", "Approved", [], [], [], [], null)],
            Feedback = [new AttemptFeedbackDto("build", 1, "verify", "exit-code", "feedback", "details", [])],
            Reviews = [Review(1, "approved", "review summary")], ChangedFiles = ["a.cs"],
            Unblocks = [new UnblockDto("ready", T0)],
            Evidence = new([], [], [new ReviewerResultDto("security", null, 1, "pass", "panel summary", 1, [], [])])
        };
        var cut = RenderDetail(7);
        // Keep the live DOM reads and clicks on the renderer dispatcher so the page's
        // periodic refresh cannot interleave with a disclosure interaction.
        await cut.InvokeAsync(() =>
        {
        var sections = new[] { "snapshot", "attempts", "task-completion", "unblocks", "executions", "request-policy", "scorecard", "specification", "evidence", "review-panel", "reviews", "changed-files" };
        Assert.Equal(sections.Length, cut.FindAll(".detail-section-toggle").Count);
        foreach (var id in sections)
        {
            var button = Disclosure(cut, id);
            Assert.False(string.IsNullOrWhiteSpace(button.TextContent));
            Assert.Equal("H2", button.ParentElement!.TagName);
            Assert.Equal("false", button.GetAttribute("aria-expanded"));
            var contentId = button.GetAttribute("aria-controls");
            Assert.True(cut.Find($"#{contentId}").HasAttribute("hidden"));
            button.Click();
            // Allow the parent to render the updated parameter back to the child.
            cut.WaitForAssertion(() =>
            {
                Assert.Equal("true", Disclosure(cut, id).GetAttribute("aria-expanded"));
                Assert.False(cut.Find($"#{contentId}").HasAttribute("hidden"));
                Assert.NotEmpty(cut.Find($"#{contentId}").TextContent.Trim());
            });
            Disclosure(cut, id).Click();
            cut.WaitForAssertion(() => Assert.True(cut.Find($"#{contentId}").HasAttribute("hidden")));
        }
        Assert.Contains("(1)", Disclosure(cut, "executions").TextContent);
        Assert.Equal("false", cut.Find(".tasks button").GetAttribute("aria-expanded"));
        cut.Find(".tasks button").Click();
        Assert.Equal(2, cut.FindAll(".tasks tbody tr").Count);
        cut.Find(".tasks button").Click();
        Assert.Empty(cut.FindAll(".tasks table"));
        Assert.False(cut.Find("dl.meta").HasAttribute("hidden"));
        Assert.Null(cut.Find("dl.meta").Closest(".run-detail-section"));
        });
    }

    [Fact]
    public void Open_sections_and_unsent_panel_work_survive_hide_refresh_reconnect_and_replan()
    {
        var run = RepoRun(7) with { State = "ReviewFailed", ExecutionCount = 1 };
        var reviewer = new ReviewerResultDto("security", null, 1, "fail", "summary", 1,
            [new("security:1:f1", "must", "a.cs", 1, "problem", "fix", "")], []);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Executions = [SomeExecution()], Tasks = [TaskOf(1), TaskOf(2)],
            Evidence = new([], [], [reviewer])
        };
        var cut = RenderDetail(7);
        Disclosure(cut, "executions").Click();
        Disclosure(cut, "review-panel").Click();
        cut.Find(".tasks button").Click();
        var panel = cut.FindComponent<CFactory.Dashboard.Components.ReviewPanelBlock>().Instance;
        cut.Find(".panel-check").Change(true);
        cut.Find(".panel-note").Input("  keep my note  ");
        Disclosure(cut, "review-panel").Click();
        Disclosure(cut, "review-panel").Click();

        void AssertPreserved()
        {
            Assert.Equal("true", Disclosure(cut, "executions").GetAttribute("aria-expanded"));
            Assert.Equal("true", Disclosure(cut, "review-panel").GetAttribute("aria-expanded"));
            Assert.Equal("true", cut.Find(".tasks button").GetAttribute("aria-expanded"));
            Assert.Same(panel, cut.FindComponent<CFactory.Dashboard.Components.ReviewPanelBlock>().Instance);
            Assert.True(cut.Find(".panel-check").HasAttribute("checked"));
            Assert.Equal("  keep my note  ", cut.Find(".panel-note").GetAttribute("value"));
        }
        _store.Append(7, Out(0, "live"));
        cut.WaitForAssertion(AssertPreserved);
        cut.Render(); // clock/ordinary parent render
        AssertPreserved();
        var updated = run with { FinishedExecutionCount = 1, TaskCount = 3 };
        _source.Detail = _source.Detail with
        {
            Run = updated, Tasks = [TaskOf(1), TaskOf(2), TaskOf(4, plan: 2)],
            Replans = [new ReplanDto(2, 2, true, "split", [], T0)],
            Evidence = new([], [], [reviewer, new ReviewerResultDto("quality", null, 1, "pass", "done", 2, [], [])])
        };
        _store.Apply(updated);
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(2, cut.FindAll(".panel-reviewer").Count);
            Assert.Contains("split", cut.Find(".task-replan").TextContent);
            AssertPreserved();
        });
        _store.SetDisconnected("c1");
        _source.Detail = _source.Detail with { Output = [Out(0, "live"), Out(1, "backfill")] };
        _store.SetConnected("c2", new FactoryStateDto("BOX", [updated]));
        cut.WaitForAssertion(() => { Assert.Contains("2 lines", cut.Find(".output-section .output-count").TextContent); AssertPreserved(); });
        cut.Find(".panel-send-selected").Click();
        cut.WaitForAssertion(() => Assert.Single(_actions.Fixes));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new FixRequest(["security:1:f1"], "keep my note", false)),
            System.Text.Json.JsonSerializer.Serialize(_actions.Fixes[0]));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("single-task")]
    public void Tasks_and_panel_drafts_survive_temporarily_unavailable_optional_data(string unavailable)
    {
        var run = Run(7, "ReviewFailed");
        var reviewer = new ReviewerResultDto("security", null, 1, "fail", "summary", 1,
            [new("security:1:f1", "must", "a.cs", 1, "problem", "fix", "")], []);
        var original = Detail(run) with
        {
            Tasks = [TaskOf(1), TaskOf(2)], Evidence = new([], [], [reviewer])
        };
        _source.Detail = original;
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        cut.Find(".tasks button").Click();
        Disclosure(cut, "review-panel").Click();
        var tasks = cut.FindComponent<CFactory.Dashboard.Components.TasksBlock>().Instance;
        var panel = cut.FindComponent<CFactory.Dashboard.Components.ReviewPanelBlock>().Instance;
        cut.InvokeAsync(() => cut.Find(".panel-check").Change(true));
        cut.InvokeAsync(() => cut.Find(".panel-note").Input("  original note  "));

        var changed = run with { ExecutionCount = 1 };
        _source.Detail = original with
        {
            Run = changed,
            Tasks = unavailable == "missing" ? null : unavailable == "empty" ? [] : [TaskOf(1)],
            Evidence = unavailable == "missing" ? null : new([], [], [])
        };
        _store.Apply(changed);
        cut.WaitForAssertion(() =>
        {
            Assert.True(cut.Find(".run-tasks-slot").HasAttribute("hidden"));
            Assert.True(cut.Find(".run-panel-slot").HasAttribute("hidden"));
            Assert.Same(tasks, cut.FindComponent<CFactory.Dashboard.Components.TasksBlock>().Instance);
            Assert.Same(panel, cut.FindComponent<CFactory.Dashboard.Components.ReviewPanelBlock>().Instance);
        });

        // A reconnect backfill restores the optional data, without recreating either child.
        _store.SetDisconnected("c1");
        _source.Detail = original with { Run = changed };
        _store.SetConnected("c2", new FactoryStateDto("BOX", [changed]));
        cut.WaitForAssertion(() =>
        {
            Assert.False(cut.Find(".run-tasks-slot").HasAttribute("hidden"));
            Assert.False(cut.Find(".run-panel-slot").HasAttribute("hidden"));
            Assert.Equal("true", cut.Find(".tasks button").GetAttribute("aria-expanded"));
            Assert.Equal(2, cut.FindAll(".tasks tbody tr").Count);
            Assert.Equal("true", Disclosure(cut, "review-panel").GetAttribute("aria-expanded"));
            Assert.True(cut.Find(".panel-check").HasAttribute("checked"));
            Assert.Equal("  original note  ", cut.Find(".panel-note").GetAttribute("value"));
        });
        Disclosure(cut, "review-panel").Click();
        Disclosure(cut, "review-panel").Click();
        cut.Find(".panel-send-selected").Click();
        cut.WaitForAssertion(() => Assert.Single(_actions.Fixes));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(new FixRequest(["security:1:f1"], "original note", false)),
            System.Text.Json.JsonSerializer.Serialize(_actions.Fixes[0]));

        // The lifetime is this run, not the page instance.
        var other = Run(8, "ReviewFailed");
        _source.Details[8] = original with { Run = other };
        _store.Apply(other);
        cut.Render(p => p.Add(c => c.Id, 8));
        cut.WaitForAssertion(() =>
        {
            Assert.NotSame(tasks, cut.FindComponent<CFactory.Dashboard.Components.TasksBlock>().Instance);
            Assert.NotSame(panel, cut.FindComponent<CFactory.Dashboard.Components.ReviewPanelBlock>().Instance);
            Assert.Equal("false", cut.Find(".tasks button").GetAttribute("aria-expanded"));
            Assert.Equal("false", Disclosure(cut, "review-panel").GetAttribute("aria-expanded"));
            Assert.False(cut.Find(".panel-check").HasAttribute("checked"));
            Assert.Equal("", cut.Find(".panel-note").GetAttribute("value"));
        });
    }

    [Theory]
    [InlineData("NeedsClarification", true)]
    [InlineData("Stopped", false)]
    public void Specification_hints_remain_accessible_with_original_state_gating(string state, bool canProceed)
    {
        var run = Run(7, state);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Specification = Spec("needs-clarification") with { HasProposal = true } };
        var cut = RenderDetail(7);
        Assert.Equal("false", Disclosure(cut, "specification").GetAttribute("aria-expanded"));
        Disclosure(cut, "specification").Click();
        var hints = cut.Find(".spec-hints").TextContent;
        Assert.Contains("/factory-update-pbi 7", hints);
        Assert.Equal(canProceed, hints.Contains("cfactory proceed 7"));
        Disclosure(cut, "specification").Click();
        Disclosure(cut, "specification").Click();
        Assert.Equal(hints, cut.Find(".spec-hints").TextContent);
    }

    [Fact]
    public void Disclosure_state_survives_temporary_section_absence_but_resets_for_another_run()
    {
        var run = Run(7);
        var other = Run(8);
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run, other]));
        _source.Details[7] = Detail(run) with { Executions = [SomeExecution()] };
        _source.Details[8] = Detail(other) with { Executions = [SomeExecution() with { RunId = 8 }] };
        var cut = RenderDetail(7);
        Disclosure(cut, "executions").Click();
        var changed = run with { ExecutionCount = 2 };
        _source.Details[7] = Detail(changed);
        _store.Apply(changed);
        cut.WaitForAssertion(() => Assert.Empty(cut.FindAll("[data-detail-section='executions']")));
        changed = changed with { ExecutionCount = 3 };
        _source.Details[7] = Detail(changed) with { Executions = [SomeExecution()] };
        _store.Apply(changed);
        cut.WaitForAssertion(() => Assert.Equal("true", Disclosure(cut, "executions").GetAttribute("aria-expanded")));
        cut.Render(p => p.Add(c => c.Id, 8));
        cut.WaitForAssertion(() => Assert.Equal("false", Disclosure(cut, "executions").GetAttribute("aria-expanded")));
    }

    [Fact]
    public void Last_round_decision_controls_keep_their_gating_after_expansion()
    {
        var run = Run(7, "ReviewFailed");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with
        {
            Evidence = new([], [], [new ReviewerResultDto("security", null, 3, "fail", "summary", 1,
                [new("f1", "must", null, null, "problem", null, "")], [])])
        };
        var cut = RenderDetail(7);
        Disclosure(cut, "review-panel").Click();
        cut.Find(".panel-check").Change(true);
        Assert.True(cut.Find(".panel-send-selected").HasAttribute("disabled"));
        Assert.True(cut.Find(".panel-send-all").HasAttribute("disabled"));
        Assert.False(cut.Find(".panel-accept").HasAttribute("disabled"));
        cut.Find(".panel-accept").Click();
        cut.WaitForAssertion(() => Assert.Equal(["accept:7"], _actions.Calls));
        Assert.Empty(cut.FindAll(".action-confirm"));
    }

    private sealed class FakeMetricsSource(ScorecardDto? scorecard) : IMetricsSource
    {
        public Task<ScorecardDto?> GetScorecardAsync(long runId) => Task.FromResult(scorecard);
        public Task<MetricsDto?> GetMetricsAsync(MetricsQuery query) => Task.FromResult<MetricsDto?>(null);
    }

    private static ScorecardDto SomeScorecard() => new(
        7, "succeeded", 2, 2, 0, 0.5, 1.5,
        new Dictionary<string, int>(), 1, [], new Dictionary<string, int>(), false, null, 3, 10, 2,
        [], new RoleUsageDto("total", 100, 10, 5, 50, null), 600, 0, 600, 12);

    private static ExecutionDto SomeExecution() =>
        new(1, 7, "implement", "implement", "haiku", "Succeeded", T0, T0.AddMinutes(1), 10, 5, null);

    [Fact]
    public void The_scorecard_block_follows_the_executions_block_for_a_repository_run()
    {
        Services.AddSingleton<IMetricsSource>(new FakeMetricsSource(SomeScorecard()));
        var run = Run(7, "Succeeded") with { Repo = "repo-a" };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Executions = [SomeExecution()] };

        var cut = RenderDetail(7);

        var markup = cut.Markup;
        var exec = markup.IndexOf("data-section=\"executions\"", StringComparison.Ordinal);
        var score = markup.IndexOf("data-section=\"scorecard\"", StringComparison.Ordinal);
        Assert.True(exec >= 0, "executions block missing");
        Assert.True(score > exec, "scorecard must follow executions");
    }

    [Fact]
    public void The_scorecard_block_is_absent_for_a_run_without_a_repository()
    {
        Services.AddSingleton<IMetricsSource>(new FakeMetricsSource(SomeScorecard()));
        var run = Run(7, "Succeeded");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        _source.Detail = Detail(run) with { Executions = [SomeExecution()] };

        var cut = RenderDetail(7);

        Assert.DoesNotContain("data-section=\"scorecard\"", cut.Markup);
    }

    [Fact]
    public void Markdown_policy_distinguishes_inclusion_from_local_handoff_and_escapes_definition_ids()
    {
        var run = Run(7, "Failed");
        var revision = new string('A', 64);
        var first = new PolicyDefinitionDto(0, "<em>policy</em>", new string('B', 64));
        var second = new PolicyDefinitionDto(1, first.Id, new string('C', 64));
        ExecutionDto Row(long id, string stage = "review", string role = "review") =>
            new(id, run.Id, stage, role, "fixture", "Failed", T0, T0, 0, 0, null);
        _source.Detail = Detail(run) with { Executions = [Row(1, "review:quality#2"), Row(2), Row(3), Row(4), Row(5, "verify", "factory"), Row(6)] };
        _source.Policy = new(run.Id, new(revision, [first, second]), new Dictionary<long, RequestPolicyDto>
        {
            [1] = new(true, "intent-recorded", revision, [second, first, second], Reviewer: "quality", Round: 2),
            [2] = new(true, "runner-returned", revision, []),
            [4] = new(false, "not-dispatched", revision, null),
            [5] = new(null, "not-applicable", null, null),
            [6] = new(true, "unknown", revision, [first])
        });
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        Assert.Empty(cut.FindAll(".policy-evidence"));
        cut.Find("[data-detail-section='request-policy'] button").Click();
        cut.WaitForAssertion(() => Assert.Equal(revision, cut.Find(".captured-policy-revision").TextContent));

        string Text(int id) => cut.Find($"[data-execution-id='{id}']").TextContent;
        Assert.Equal(new[] { first.Revision, second.Revision }, cut.FindAll(".policy-inventory .policy-rule-revision").Select(e => e.TextContent));
        Assert.Equal(revision, cut.Find("[data-execution-id='1'] .request-policy-revision").TextContent);
        Assert.Equal(new[] { second.Revision, first.Revision, second.Revision },
            cut.FindAll("[data-execution-id='1'] .included-policy-rules .policy-rule-revision").Select(e => e.TextContent));
        Assert.Contains("Request prepared.", Text(1));
        Assert.Contains("Reviewer: quality · Round 2", Text(1));
        Assert.Contains("Handoff intent recorded; local invocation unconfirmed", Text(1));
        Assert.Contains("Local runner returned", Text(2));
        Assert.Contains("No Markdown rule definitions included. Other instructions may still be present.", Text(2));
        Assert.Contains("Handoff unknown", Text(3));
        Assert.Contains("Markdown rule inclusion unknown", Text(3));
        Assert.Contains("Not dispatched", Text(4));
        Assert.Contains("Preparation failed or was cancelled before handoff", Text(4));
        Assert.Contains("Not applicable: factory execution, not an agent request", Text(5));
        Assert.Empty(cut.FindAll("[data-execution-id='5'] .policy-inclusion"));
        Assert.Contains("Handoff unknown", Text(6));
        Assert.Contains(first.Revision, Text(6));
        Assert.Contains(first.Id, Text(1));
        Assert.Empty(cut.FindAll(".policy-evidence em"));
        Assert.Contains("do not establish provider or model receipt", cut.Find(".policy-evidence").TextContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Markdown_policy_keeps_known_empty_inventory_distinct_from_an_older_detail_without_policy(bool captured)
    {
        var run = Run(7, "Succeeded");
        _source.Detail = Detail(run, "original PBI") with { CapturedPolicy = captured ? new("empty-revision", []) : null };
        _store.SetConnected("c1", new FactoryStateDto("BOX", [run]));
        var cut = RenderDetail(7);
        cut.Find("[data-detail-section='request-policy'] button").Click();
        cut.WaitForAssertion(() => Assert.Contains(captured ? "captured inventory is empty" : "Captured policy unknown or unavailable",
            cut.Find(".policy-evidence").TextContent));
        cut.WaitForAssertion(() => Assert.Equal("original PBI", cut.Find(".snapshot").TextContent));
    }

    [Fact]
    public async Task Navigating_away_cancels_the_optional_policy_read_without_delaying_other_detail()
    {
        var a = Run(7, "Succeeded");
        var b = Run(8, "Succeeded");
        _source.Details[7] = Detail(a, "PBI A");
        _source.Details[8] = Detail(b, "PBI B");
        _store.SetConnected("c1", new FactoryStateDto("BOX", [a, b]));
        var readStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<RunPolicyDetailDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _source.PolicyReader = (id, ct) =>
        {
            if (id == 8) return Task.FromException<RunPolicyDetailDto?>(new IOException("optional read failed"));
            readStarted.SetResult(ct);
            return release.Task; // Even a source that completes after cancellation must not paint the next page.
        };
        var cut = RenderDetail(7);
        const string toggle = "[data-detail-section='request-policy'] button";
        var click = cut.Find(toggle).ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        try
        {
            var token = await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cut.WaitForAssertion(() => Assert.Equal("PBI A", cut.Find(".snapshot").TextContent));
            cut.Render(p => p.Add(c => c.Id, 8));
            Assert.True(token.IsCancellationRequested);
            cut.WaitForAssertion(() => Assert.Equal("PBI B", cut.Find(".snapshot p").TextContent));
        }
        finally
        {
            release.TrySetResult(new(7, new("old-run-revision", []), new Dictionary<long, RequestPolicyDto>()));
            await click;
        }
        cut.Find(toggle).Click();
        Assert.DoesNotContain("old-run-revision", cut.Markup);
        Assert.Contains("Captured policy unknown or unavailable", cut.Find(".policy-evidence").TextContent);
        Assert.Empty(cut.FindAll("[data-detail-section='request-policy'] [role='status']"));
    }

    private sealed class FakeActionSource : IRunActionSource
    {
        public List<string> Calls { get; } = [];
        public Task<RunActionResultDto>? Pending { get; set; }
        public RunActionResultDto Result { get; set; } = new(true, "done");

        private Task<RunActionResultDto> Do(string name, long id)
        {
            Calls.Add($"{name}:{id}");
            return Pending ?? Task.FromResult(Result);
        }

        public Task<RunActionResultDto> StopRunAsync(long runId) => Do("stop", runId);
        public Task<RunActionResultDto> HoldRunAsync(long runId) => Do("hold", runId);
        public Task<RunActionResultDto> UnholdRunAsync(long runId) => Do("unhold", runId);
        public Task<RunActionResultDto> ResumeRunAsync(long runId) => Do("resume", runId);
        public List<FixRequest> Fixes { get; } = [];
        public Task<RunActionResultDto> FixRunAsync(long runId, FixRequest request) { Fixes.Add(request); return Do("fix", runId); }
        public Task<RunActionResultDto> AcceptRunAsync(long runId, AcceptRequest request) => Do("accept", runId);
        public List<RetryRequest> Retries { get; } = [];
        public Task<RunActionResultDto> RetryRunAsync(long runId, RetryRequest request) { Retries.Add(request); return Do("retry", runId); }
        public List<UnblockRequest> Unblocks { get; } = [];
        public Task<RunActionResultDto> UnblockRunAsync(long runId, UnblockRequest request) { Unblocks.Add(request); return Do("unblock", runId); }
        public Task<RunActionResultDto> ProceedRunAsync(long runId) => Do("proceed", runId);
        public Task<RunActionResultDto> CleanRunAsync(long runId) => Do("clean", runId);
        public Task<RunActionResultDto> OpenPullRequestAsync(long runId) => Do("pull-request", runId);
    }

    private sealed class FakeDetailSource : IRunDetailSource
    {
        public RunDetailDto? Detail { get; set; }
        public RunPolicyDetailDto? Policy { get; set; }
        public Func<long, CancellationToken, Task<RunPolicyDetailDto?>>? PolicyReader { get; set; }
        public Task<RunPolicyDetailDto?> GetRunPolicyAsync(long runId, CancellationToken cancellationToken) =>
            PolicyReader?.Invoke(runId, cancellationToken) ?? Task.FromResult(Policy);
        public Dictionary<long, RunDetailDto> Details { get; } = [];
        public Task? Gate { get; set; }

        public async Task<RunDetailDto?> GetRunDetailAsync(long runId)
        {
            // The answer is fixed when the request is made, like a real factory's; the gate only delays delivery.
            var answer = Details.TryGetValue(runId, out var d) ? d
                : Detail is not null && Detail.Run.Id == runId ? Detail : null;
            if (Gate is { } gate) await gate;
            return answer;
        }
    }
}
