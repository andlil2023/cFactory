using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

public class ReviewPanelEvidenceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static async Task<(InMemoryRunStore Store, Run Run)> SeedAsync()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
        await store.AddSpecificationAsync(run.Id, new Specification(1, SpecificationOutcome.Clear, "S",
            [new Criterion("AC1", "One", null, CriterionCheck.Test, null),
             new Criterion("AC2", "Two", null, CriterionCheck.Review, null)], [], []));
        return (store, run);
    }

    private static ReviewFinding Must(string problem) => new(RuleSeverity.Must, null, "a.cs", 3, problem, "fix it");

    private static Review Panel(string reviewer, int round, ReviewStatus status, IReadOnlyList<ReviewFinding>? findings = null,
        IReadOnlyList<CriterionResult>? criteria = null) =>
        new(1, 100 + round, status == ReviewStatus.Pass, "summary", [], findings ?? [], Criteria: criteria)
        {
            Reviewer = reviewer, Round = round, Model = "sonnet", Status = status,
        };

    [Fact]
    public async Task Evidence_lists_every_round_per_reviewer_with_decisions()
    {
        var (store, run) = await SeedAsync();
        var acceptance = await store.AddReviewAsync(run.Id, Panel("acceptance", 1, ReviewStatus.Pass,
            criteria: [new CriterionResult("AC1", true, "ok"), new CriterionResult("AC2", true, "ok")]));
        var coverage = await store.AddReviewAsync(run.Id,
            Panel("test-coverage", 1, ReviewStatus.Fail, [Must("no test"), Must("error path"), new ReviewFinding(RuleSeverity.Should, null, null, null, "naming", null)]));
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack,
            [$"{coverage}:0"], [$"{coverage}:1"], "please"));
        await store.AddReviewAsync(run.Id, Panel("test-coverage", 2, ReviewStatus.Pass));

        var mapper = new DtoMapper { Config = new FactoryConfig { MaxReviewRounds = 4 } };
        var evidence = (await mapper.BuildDetailAsync(store, run.Id))!.Evidence!;

        Assert.Equal(4, evidence.MaxReviewRounds);
        Assert.Empty(evidence.RoutingRounds);
        Assert.Equal([("acceptance", 1, "pass"), ("test-coverage", 1, "fail"), ("test-coverage", 2, "pass")],
            evidence.Reviewers.Select(r => (r.Name, r.Round, r.Status)));
        var failed = evidence.Reviewers[1];
        Assert.Equal([($"{coverage}:0", "must", "sent-back"), ($"{coverage}:1", "must", "dismissed"), ($"{coverage}:2", "should", "")],
            failed.Findings.Select(f => (f.Ref, f.Severity, f.Decision)));
        Assert.Equal("sonnet", failed.Model);
        var decision = Assert.Single(evidence.Decisions);
        Assert.Equal(("send-back", 1, "please"), (decision.Action, decision.Round, decision.Note));
        Assert.Equal([$"{coverage}:0"], decision.Selected);
        Assert.True(acceptance > 0);
    }

    [Fact]
    public async Task Detail_projects_history_without_changing_references_or_decisions()
    {
        var (store, run) = await SeedAsync();
        ReviewFinding[] findings =
        [
            new(RuleSeverity.Must, "R1", "a.cs", 3, "first", "fix", "AC1") { History = "new" },
            new(RuleSeverity.Must, null, "b.cs", 4, "second", null, "AC2") { History = "repeat" },
            new(RuleSeverity.Should, null, null, null, "legacy", null),
        ];
        await store.AddReviewAsync(run.Id, new Review(1, 10, false, "task", [], findings, Task: 1));
        var panelId = await store.AddReviewAsync(run.Id, Panel("test-coverage", 2, ReviewStatus.Fail, findings));
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(2, ReviewAction.SendBack,
            [$"{panelId}:0"], [$"{panelId}:1"], null));

        var detail = (await new DtoMapper().BuildDetailAsync(store, run.Id))!;
        Assert.Equal(2, detail.Reviews!.Count);
        foreach (var review in detail.Reviews)
        {
            Assert.Equal(new[] { "new", "repeat", null }, review.Findings.Select(f => f.History));
            Assert.Equal(new[] { "must", "must", "should" }, review.Findings.Select(f => f.Severity));
            Assert.Equal(new[] { "first", "second", "legacy" }, review.Findings.Select(f => f.Problem));
            Assert.Equal("R1", review.Findings[0].Rule);
            Assert.Equal("AC1", review.Findings[0].Criterion);
            Assert.Equal("a.cs", review.Findings[0].File);
            Assert.Equal(3, review.Findings[0].Line);
            Assert.Equal("fix", review.Findings[0].Fix);
        }
        var panel = Assert.Single(detail.Evidence!.Reviewers);
        Assert.Equal(new[] { $"{panelId}:0", $"{panelId}:1", $"{panelId}:2" }, panel.Findings.Select(f => f.Ref));
        Assert.Equal(new[] { "sent-back", "dismissed", "" }, panel.Findings.Select(f => f.Decision));
        Assert.Equal(new[] { "new", "repeat", null }, panel.Findings.Select(f => f.History));
        Assert.Equal(new[] { "must", "must", "should" }, panel.Findings.Select(f => f.Severity));
        Assert.Equal(new[] { "first", "second", "legacy" }, panel.Findings.Select(f => f.Problem));
    }

    [Fact]
    public async Task Legacy_final_review_maps_to_acceptance_round_1()
    {
        var (store, run) = await SeedAsync();
        await store.AddReviewAsync(run.Id, new Review(1, 5, false, "no", [], [],
            Criteria: [new CriterionResult("AC1", true, "ok"), new CriterionResult("AC2", false, "missing")]));

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;

        var legacy = Assert.Single(evidence.Reviewers);
        Assert.Equal(("acceptance", 1, "fail"), (legacy.Name, legacy.Round, legacy.Status));
        Assert.Equal(["met", "not met"], evidence.Criteria.Select(c => c.Status));
    }

    [Fact]
    public async Task Criteria_less_task_less_review_is_not_an_acceptance_entry()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
        await store.AddReviewAsync(run.Id, new Review(1, 5, true, "old per-attempt review", [], []));

        Assert.Null((await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence);

        var (store2, run2) = await SeedAsync();
        await store2.AddReviewAsync(run2.Id, new Review(1, 5, true, "old per-attempt review", [], []));
        var evidence = (await new DtoMapper().BuildDetailAsync(store2, run2.Id))!.Evidence!;
        Assert.Empty(evidence.Reviewers);
    }

    [Fact]
    public async Task Evidence_exists_for_run_without_specification()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
        Assert.Null((await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence);

        await store.AddReviewAsync(run.Id, Panel("code-quality", 1, ReviewStatus.Fail, [Must("bad")]));

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;
        Assert.Empty(evidence.Criteria);
        Assert.Equal("fail", Assert.Single(evidence.Reviewers).Status);
    }

    [Fact]
    public async Task Overruled_reviewer_shows_passed_by_decision()
    {
        var (store, run) = await SeedAsync();
        var acceptance = await store.AddReviewAsync(run.Id, Panel("acceptance", 1, ReviewStatus.Fail,
            criteria: [new CriterionResult("AC1", true, "ok"), new CriterionResult("AC2", false, "missing")]));
        var edge = await store.AddReviewAsync(run.Id, Panel("edge-cases", 1, ReviewStatus.Fail, [Must("overflow")]));
        await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack,
            [$"{acceptance}:criterion:AC2"], [$"{edge}:0"], null));
        await store.AddReviewAsync(run.Id, Panel("acceptance", 2, ReviewStatus.Pass,
            criteria: [new CriterionResult("AC1", true, "ok"), new CriterionResult("AC2", true, "ok")]));

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;

        Assert.Equal([("acceptance", 1, "fail"), ("edge-cases", 1, "fail"), ("acceptance", 2, "pass"), ("edge-cases", 2, "passed-by-decision")],
            evidence.Reviewers.Select(r => (r.Name, r.Round, r.Status)).OrderBy(x => x.Item2).ThenBy(x => x.Item1 == "acceptance" ? 0 : 1));
    }

    [Fact]
    public async Task Verdict_arriving_during_detail_read_includes_its_committed_routing_and_human_decision()
    {
        var (store, run) = await SeedAsync();
        var gated = new GatedRunStore(store);
        var read = new GatedRunStore.Gate();
        gated.BeforeListReviews = async () =>
        {
            read.EnteredSignal.TrySetResult();
            await read.Released.Task;
        };
        var prior = await store.AddReviewAsync(run.Id, Panel("acceptance", 1, ReviewStatus.Fail, [Must("guard")],
            [new CriterionResult("AC2", false, "not met")]));
        var ui = await store.AddReviewAsync(run.Id, Panel("ui", 1, ReviewStatus.Fail, [Must("old UI concern")]));
        var detailTask = new DtoMapper().BuildDetailAsync(gated, run.Id);
        AgentExecution reviewer;
        const string reason = "Changed file 'src/Order’s (draft), next.cs' matches 'src/**'.";
        try
        {
            await read.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack,
                [$"{prior}:0"], [$"{prior}:criterion:AC2", $"{ui}:0"], "Dismiss AC2 and UI")
            {
                // A later committed routing snapshot overrides the policy saved while this destination was pending.
                CarryDismissalsIntoPendingRound = true,
            });
            var routing = await store.AddExecutionAsync(run.Id, ReviewerRoutingRound.Stage, "factory", "");
            await store.AppendOutputAsync(routing.Id, ReviewerRoutingRound.OutputKind,
                System.Text.Json.JsonSerializer.Serialize(new ReviewerRoutingRound(2,
                    [new("acceptance", true, reason), new("ui", false, "No matching UI paths.")])));
            await store.FinishExecutionAsync(routing.Id, ExecutionState.Succeeded, 0, 0, null);
            reviewer = await store.AddExecutionAsync(run.Id, "review:acceptance#2", "review", "sonnet");
            await store.AddReviewAsync(run.Id, Panel("acceptance", 2, ReviewStatus.Pass,
                criteria: [new CriterionResult("AC2", false, "still not met")]) with { ExecutionId = reviewer.Id });
        }
        finally { read.Release(); }

        var detail = (await detailTask.WaitAsync(TimeSpan.FromSeconds(10)))!;
        Assert.Contains(detail.Executions, e => e.Id == reviewer.Id);
        Assert.Contains(detail.Reviews!, r => r.ExecutionId == reviewer.Id);
        var evidence = detail.Evidence!;
        var snapshot = Assert.Single(evidence.RoutingRounds);
        Assert.Equal(2, snapshot.Round);
        Assert.Equal(new[] { new ReviewerSelectionDto("acceptance", true, reason), new("ui", false, "No matching UI paths.") },
            snapshot.Selections);
        var verdict = Assert.Single(evidence.Reviewers, r => r.Round == 2);
        Assert.Equal(("acceptance", "pass", reviewer.Id, "summary"), (verdict.Name, verdict.Status, verdict.ExecutionId, verdict.Summary));
        Assert.Empty(verdict.UnmetRefs);
        Assert.Contains($"{prior}:criterion:AC2", Assert.Single(evidence.Decisions).Dismissed);
        var originalUi = Assert.Single(evidence.Reviewers, r => r.Name == "ui");
        Assert.Equal("dismissed", Assert.Single(originalUi.Findings).Decision);

        using var context = new BunitContext();
        context.Services.AddSingleton<IRunActionSource>(new FactoryStateStore());
        var panel = context.Render<ReviewPanelBlock>(p => p.Add(c => c.Evidence, evidence));
        var current = panel.Find(".review-panel > details.panel-reviewer");
        Assert.Equal("pass", current.QuerySelector(".badge-pass")!.TextContent);
        Assert.Equal($"Selected: {reason}", current.QuerySelector(".panel-routing-reason")!.TextContent);
        Assert.Equal("summary", current.QuerySelector(".panel-summary")!.TextContent);
        var skip = panel.Find(".review-panel > .panel-routing-only");
        Assert.Equal("Not run (skipped)", skip.QuerySelector(".badge-skipped")!.TextContent);
        Assert.Equal("No matching UI paths.", skip.QuerySelector(".panel-routing-reason")!.TextContent);
        Assert.Contains("old UI concern", panel.Find(".earlier-round").TextContent);
    }

    [Fact]
    public async Task Migrated_error_only_send_back_leaves_the_skip_current_until_an_empty_round_is_confirmed()
    {
        var directory = Directory.CreateTempSubdirectory("cf-routing-evidence-");
        var database = Path.Combine(directory.FullName, "runs.db");
        try
        {
            await using var store = new SqliteRunStore(database, TimeProvider.System);
            await store.InitializeAsync();
            var run = await store.AddRunAsync("text", "title", PbiSnapshot.Create("text"));
            const string skipReason = "No matching UI paths.";
            var routing = await store.AddExecutionAsync(run.Id, ReviewerRoutingRound.Stage, "factory", "");
            await store.AppendOutputAsync(routing.Id, ReviewerRoutingRound.OutputKind,
                System.Text.Json.JsonSerializer.Serialize(new ReviewerRoutingRound(1,
                    [new("code-quality", true, "Changed source."), new("ui", false, skipReason)])));
            await store.FinishExecutionAsync(routing.Id, ExecutionState.Succeeded, 0, 0, null);
            var reviewer = await store.AddExecutionAsync(run.Id, "review:code-quality#1", "review", "sonnet");
            await store.FinishExecutionAsync(reviewer.Id, ExecutionState.Failed, 0, 0, "agent failed");
            var error = await store.AddReviewAsync(run.Id, Panel("code-quality", 1, ReviewStatus.Error) with { ExecutionId = reviewer.Id });
            await store.AddReviewDecisionAsync(run.Id, new ReviewDecision(1, ReviewAction.SendBack, [$"{error}:error"], [], null));
            await store.SetRunStateAsync(run.Id, RunState.Stopped);

            // Recreate the v21 database: the send-back was saved, but the next panel never started.
            await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString()))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "ALTER TABLE replans DROP COLUMN limits_json; ALTER TABLE tasks DROP COLUMN assigned_blockers; ALTER TABLE review_decisions DROP COLUMN carry_pending_dismissals; DROP TABLE legacy_review_round_evidence; PRAGMA user_version=21;";
                await command.ExecuteNonQueryAsync();
            }
            await store.InitializeAsync();
            Assert.Equal(new LegacyReviewRoundEvidence(2, false), Assert.Single(await store.ListLegacyReviewRoundEvidenceAsync(run.Id)));

            var mapper = new DtoMapper();
            var before = (await mapper.BuildDetailAsync(store, run.Id))!;
            Assert.Null(before.Evidence!.LatestEmptyLegacyReviewRound);

            using var context = new BunitContext();
            context.Services.AddSingleton<IRunActionSource>(new FactoryStateStore());
            var progress = context.Render<RunProgressOverview>(p => p.Add(c => c.Progress, RunProgress.From(before.Run, before, T0)));
            var panel = context.Render<ReviewPanelBlock>(p => p.Add(c => c.Evidence, before.Evidence!));
            Assert.Equal("ui: Not run (skipped)", Assert.Single(progress.FindAll(".progress-badge.badge-skipped")).GetAttribute("aria-label"));
            Assert.Contains("round 1 of", panel.Find(".review-panel h2").TextContent);
            Assert.Equal(skipReason, panel.Find(".review-panel > .panel-routing-only .panel-routing-reason").TextContent);
            Assert.Empty(panel.FindAll(".earlier-round"));
            Assert.DoesNotContain("No reviewers ran in this round.", panel.Markup);

            await store.RecordEmptyLegacyReviewRoundAsync(run.Id, 2);
            var after = (await mapper.BuildDetailAsync(store, run.Id))!;
            Assert.Equal(2, after.Evidence!.LatestEmptyLegacyReviewRound);
            progress.Render(p => p.Add(c => c.Progress, RunProgress.From(after.Run, after, T0)));
            panel.Render(p => p.Add(c => c.Evidence, after.Evidence!));
            Assert.Empty(progress.FindAll(".progress-badge"));
            Assert.Contains("round 2 of", panel.Find(".review-panel h2").TextContent);
            Assert.Contains("No reviewers ran in this round.", panel.Markup);
            Assert.Equal(skipReason, panel.Find(".earlier-round .panel-routing-only .panel-routing-reason").TextContent);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task An_errored_review_that_a_later_review_of_the_same_round_replaced_is_not_listed()
    {
        var (store, run) = await SeedAsync();
        await store.AddReviewAsync(run.Id, Panel("code-quality", 1, ReviewStatus.Error));
        await store.AddReviewAsync(run.Id, Panel("edge-cases", 1, ReviewStatus.Error));
        await store.AddReviewAsync(run.Id, Panel("code-quality", 1, ReviewStatus.Pass));

        var evidence = (await new DtoMapper().BuildDetailAsync(store, run.Id))!.Evidence!;

        // The retried reviewer shows its verdict only; the reviewer that was not retried keeps its error.
        Assert.Equal([("code-quality", "pass"), ("edge-cases", "error")],
            evidence.Reviewers.Select(r => (r.Name, r.Status)).Order());
    }

    private static RunDetailDto Detail(EvidenceDto evidence, string state = "Succeeded")
    {
        var run = new RunDto(7, "pbi:42", "My title", state, null, "x", DateTimeOffset.UnixEpoch, null, null, null, 0, 0);
        return new RunDetailDto(run, "", [], [],
            Tasks: [new TaskDto(1, 1, "Do it", "d", [], [], "Done", 1, "abcdef1234567", [])], Evidence: evidence);
    }

    private static ReviewerResultDto Result(string name, int round, string status, int must = 0, int should = 0) =>
        new(name, "sonnet", round, status, "summary", round,
            [.. Enumerable.Range(0, must).Select(i => new ReviewerFindingDto($"{round}:{i}", "must", "a.cs", 1, "problem", "fix", ""))
                .Concat(Enumerable.Range(0, should).Select(i => new ReviewerFindingDto($"{round}:{must + i}", "should", null, null, "advice", null, "")))],
            []);

    [Fact]
    public void PR_description_has_reviewers_table_and_stays_under_4000_with_10_reviewers_and_3_rounds()
    {
        var reviewers = new List<ReviewerResultDto>();
        for (var round = 1; round <= 3; round++)
            for (var i = 0; i < 10; i++)
                reviewers.Add(Result($"reviewer-{i}", round, round == 3 ? "pass" : "fail", must: round == 3 ? 0 : 2, should: 1));
        var criteria = Enumerable.Range(1, 12).Select(i => new EvidenceCriterionDto($"AC{i}", $"Text {i}", "test", "met",
            new string('r', 150), [new EvidenceEntryDto("a.cs", 3, new string('n', 100))])).ToList();
        var evidence = new EvidenceDto(criteria, [new VerifyResultDto("build", true, 0, 100)], reviewers, [], 3);

        var text = PullRequestDescription.Build(Detail(evidence), "http://localhost:5000/runs/7");

        Assert.True(text.Length <= 4000, $"Length {text.Length}");
        var evidenceAt = text.IndexOf("## Evidence", StringComparison.Ordinal);
        var reviewersAt = text.IndexOf("## Reviewers", StringComparison.Ordinal);
        Assert.True(evidenceAt >= 0 && reviewersAt > evidenceAt);
        Assert.True(text.IndexOf("## Tasks", StringComparison.Ordinal) > reviewersAt);
        Assert.Contains("| Reviewer | Model | Rounds | Result | Blocking | Advisory |", text);
        Assert.Contains("| reviewer-0 | sonnet | 3 | pass | 0 | 1 |", text);
        Assert.Contains("| reviewer-9 | sonnet | 3 | pass | 0 | 1 |", text);
    }

    [Fact]
    public void PR_description_mentions_accepted_open_findings_and_note()
    {
        var evidence = new EvidenceDto([], [], [Result("code-quality", 1, "fail", must: 2)],
            [new ReviewDecisionDto(1, "accept", [], ["1:0", "1:1"], "good enough", T0)], 3);

        var text = PullRequestDescription.Build(Detail(evidence), "http://localhost:5000/runs/7");

        Assert.Contains("| code-quality | sonnet | 1 | fail | 2 | 0 |", text);
        Assert.Contains("Accepted with 2 open findings: good enough", text);
    }

    [Fact]
    public void Status_shows_review_failed_and_reviewer_lines()
    {
        var run = new RunDto(1, "text", "Job", "ReviewFailed", null, "sha", T0, T0, null, "sonnet", 0, 0);
        var evidence = new EvidenceDto([], [],
            [Result("acceptance", 1, "fail", must: 3), Result("acceptance", 2, "pass", should: 1), Result("code-quality", 2, "fail", must: 2, should: 1)], [], 3);
        var writer = new StringWriter();

        StatusFormatter.Write(writer, [run], T0.AddMinutes(5), new Dictionary<long, EvidenceDto> { [1] = evidence });

        var text = writer.ToString();
        var active = text[text.IndexOf("Active", StringComparison.Ordinal)..];
        Assert.Contains("review failed", active);
        Assert.Contains("acceptance sonnet pass (0 blocking, 1 advisory)", active);
        Assert.Contains("code-quality sonnet fail (2 blocking, 1 advisory)", active);
        Assert.DoesNotContain("3 blocking", text);
    }
}
