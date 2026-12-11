using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Dashboard;
using CFactory.Dashboard.Components;
using CFactory.Dashboard.Components.Pages;
using CFactory.Host;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace CFactory.Host.Tests;

public sealed class TaskTimelineTests
{
    [Theory]
    [InlineData(ExecutionState.Failed)]
    [InlineData(ExecutionState.Stopped)]
    [InlineData(ExecutionState.Limited)]
    public async Task Case_links_open_exact_tasks_and_keep_dispatches_separate_from_persisted_decisions_and_verdicts(ExecutionState routingState)
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = factory.Store;
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var draft = new TaskDraft("Same title", "Description", ["AC1"], []);
        var original = Assert.Single(await store.AddTasksAsync(run.Id, 1, [draft]));
        var replacement = Assert.Single(await store.ReplacePendingTasksAsync(run.Id, 2, [draft with { FixRound = 2 }]));
        var outer = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, original.Number);
        var repair = await store.AddExecutionAsync(run.Id, "implement-repair", "implement", "model", 1, original.Number);
        var firstReview = await store.AddExecutionAsync(run.Id, "review", "review", "model", 1, original.Number);
        var rerun = await store.AddExecutionAsync(run.Id, "review", "review", "model", 1, original.Number);
        var finding = new ReviewFinding(RuleSeverity.Must, "guard", "src/File.cs", 7, "Original needs a guard", "Add a guard", "AC1", "regression");
        var verdict = await store.AddReviewAsync(run.Id, new Review(1, rerun.Id, false, "Rejected replacement-free change", [], [finding], Task: original.Number));
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "verify", "failed", "Verification failed", "Check failed", []), original.Number);
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, ReviewCheck.HandoffSource, ReviewCheck.HandoffReason,
            "Handoff needs correction", "Address blocker", []), original.Number);
        var replacementOuter = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 3, replacement.Number);
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(3, "verify", "failed", "Replacement-only evidence", null, []), replacement.Number);

        var firstDispatch = await store.AddExecutionAsync(run.Id, "replan", "investigate", "model", task: original.Number);
        await store.FinishExecutionAsync(firstDispatch.Id, ExecutionState.Failed, 0, 0, null);
        var secondDispatch = await store.AddExecutionAsync(run.Id, "replan", "investigate", "model", task: original.Number);
        await store.AddReplanAsync(run.Id, new Replan(2, original.Number, secondDispatch.Id, true, "Persisted decision", []));
        await store.AddInterventionAsync(run.Id, "retry", "Operator retried the run");
        await store.AddInterventionAsync(run.Id, "stop");

        var routed = await AddRoutingAsync(1, ExecutionState.Succeeded,
            [new("security", true, "Selected by routing"), new("code-quality", true, "General coverage")]);
        var failedRouting = await AddRoutingAsync(2, routingState,
            [new("draft-only", true, "Not committed")], original.Number);
        var panelExecution = await store.AddExecutionAsync(run.Id, "review:code-quality#1", "review", "model");
        var panelVerdict = await store.AddReviewAsync(run.Id, new Review(1, panelExecution.Id, true, "Panel approval", [], [])
        {
            Reviewer = "code-quality", Round = 1, Status = ReviewStatus.Pass,
        });

        var legacyExecution = await store.AddExecutionAsync(run.Id, "final-review", "review", "model");
        var legacyVerdict = await store.AddReviewAsync(run.Id, new Review(1, legacyExecution.Id, false,
            "Legacy acceptance result", [], [], Criteria: [new("AC1", false, "Guard missing", [])]));
        var notAcceptance = await store.AddReviewAsync(run.Id, new Review(1, legacyExecution.Id, true,
            "Taskless review without criteria", [], []));

        await SetIntervalAsync(factory, outer.Id, 0, 10);
        await SetIntervalAsync(factory, repair.Id, 1, 5);
        await SetIntervalAsync(factory, firstReview.Id, 6, 7);
        await SetIntervalAsync(factory, rerun.Id, 7, 9);
        await SetIntervalAsync(factory, failedRouting.Id, 10, 11, routingState);
        // A full-detail or transcript reader would trip over this unrelated output, even on a selected execution.
        await store.AppendOutputAsync(routed.Id, "text", "unrelated transcript");
        await store.AppendOutputAsync(replacementOuter.Id, "text", "other task transcript");
        await ExecuteAsync(factory, "UPDATE output_events SET at = 'not a timestamp' WHERE kind = 'text'");

        var cases = Assert.IsType<ReliabilityCasePageDto>(await factory.Http.GetFromJsonAsync<ReliabilityCasePageDto>(
            "/api/metrics/reliability/cases?repo=repo&figure=AttemptsPerStartedTask"));
        Assert.Equal(2, cases.TotalCases);
        var oldTarget = Assert.Single(cases.Cases, row => row.Target.TaskNumber == original.Number).Target;
        var newTarget = Assert.Single(cases.Cases, row => row.Target.TaskNumber == replacement.Number).Target;
        var timeline = Assert.IsType<TaskTimelineDto>(await factory.Http.GetFromJsonAsync<TaskTimelineDto>(
            $"/api/runs/{oldTarget.RunId}/tasks/{oldTarget.TaskNumber}/timeline"));
        Assert.Equal(new TaskTimelineQuery(run.Id, original.Number), timeline.Target);
        Assert.Equal(("Same title", 1, "Replaced"), (timeline.Title, timeline.Plan, timeline.State));
        var implementations = Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.OuterImplement);
        Assert.Equal((outer.Id, (int?)1), (implementations.Id, implementations.Attempt));
        var inner = Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.VerificationRepair);
        Assert.Equal(repair.Id, inner.Id);
        Assert.Equal((int?)1, inner.Attempt);
        var outerExecution = Assert.IsType<ExecutionDto>(implementations.Execution);
        var innerExecution = Assert.IsType<ExecutionDto>(inner.Execution);
        Assert.True(outerExecution.StartedAt < innerExecution.StartedAt && innerExecution.FinishedAt < outerExecution.FinishedAt);
        Assert.Equal(firstReview.Id, Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.ReviewDispatch).Id);
        Assert.Equal(rerun.Id, Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.RepeatReviewDispatch).Id);
        Assert.Equal(new[] { outer.Id, repair.Id, firstReview.Id, rerun.Id, failedRouting.Id },
            timeline.Events.Where(e => e.Execution is not null).Select(e => e.Id));
        Assert.Equal(TaskTimelineEventKind.OtherExecution, Assert.Single(timeline.Events, e => e.Execution?.Id == failedRouting.Id).Kind);
        Assert.Equal(verdict, Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.Review).Id);
        Assert.Equal("verify", Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.Feedback).Feedback?.Source);
        Assert.Equal(ReviewCheck.HandoffReason, Assert.Single(timeline.Events, e => e.Kind == TaskTimelineEventKind.HandoffFeedback).Feedback?.Reason);
        Assert.Equal(new[] { firstDispatch.Id, secondDispatch.Id }, timeline.ReplanDispatches.Select(e => e.Id));
        Assert.Equal(secondDispatch.Id, Assert.Single(timeline.ReplanDecisions).ExecutionId);
        Assert.Equal("Operator retried the run", Assert.Single(timeline.OperatorRetries).Note);
        Assert.Equal(routed.Id, Assert.Single(timeline.PanelRouting).ExecutionId);
        Assert.Collection(timeline.PanelReviews,
            review =>
            {
                Assert.Equal(legacyVerdict, review.Id);
                Assert.Equal("rejected", review.Verdict);
                Assert.Null(review.Reviewer);
                Assert.Null(review.Round);
            },
            review => Assert.Equal(panelVerdict, review.Id));
        Assert.DoesNotContain(timeline.Events, e => e.Kind == TaskTimelineEventKind.Review && e.Id == legacyVerdict);

        var incidents = Assert.IsType<ReliabilityCasePageDto>(await factory.Http.GetFromJsonAsync<ReliabilityCasePageDto>(
            "/api/metrics/reliability/cases?repo=repo&figure=ExecutionOnlyIncidents"));
        var dispatchCase = Assert.Single(incidents.Cases, row => row.Evidence?.Id == firstDispatch.Id);
        Assert.Equal(oldTarget, dispatchCase.Target);
        var routingCase = Assert.Single(incidents.Cases, row => row.Evidence?.Id == failedRouting.Id);
        Assert.Equal(oldTarget, routingCase.Target);
        Assert.DoesNotContain(timeline.PanelReviews, r => r.ExecutionId == failedRouting.Id);
        Assert.DoesNotContain("Replacement-only evidence", JsonSerializer.Serialize(timeline));

        await using var hub = await HubHost.StartAsync();
        using var link = new DashboardLink(hub.Url, store, TimeSpan.FromMilliseconds(100));
        await link.StartAsync(CancellationToken.None);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!hub.Store.FactoryConnected) await Task.Delay(20, timeout.Token);

            using var context = new BunitContext();
            context.Services.AddSingleton(hub.Store);
            context.Services.AddSingleton<ITaskTimelineSource>(hub.Store);
            var nav = context.Services.GetRequiredService<NavigationManager>();
            var oldLink = context.Render<ReliabilityCaseLink>(p => p.Add(c => c.Target, oldTarget)).Find("a");
            var newLink = context.Render<ReliabilityCaseLink>(p => p.Add(c => c.Target, newTarget)).Find("a");
            var runLink = context.Render<ReliabilityCaseLink>(p => p.Add(c => c.Target, new ReliabilityCaseTarget(run.Id, null))).Find("a");
            Assert.Equal($"/runs/{run.Id}", runLink.GetAttribute("href"));

            var dispatchLink = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, new[] { dispatchCase }))
                .Find("td:last-child a").GetAttribute("href");
            Assert.Equal($"{oldLink.GetAttribute("href")}#execution-{firstDispatch.Id}", dispatchLink);
            nav.NavigateTo(dispatchLink!);
            RenderFragment<RouteData> found = route => builder =>
            {
                builder.OpenComponent<RouteView>(0);
                builder.AddAttribute(1, nameof(RouteView.RouteData), route);
                builder.CloseComponent();
            };
            var router = context.Render<Router>(p => p.Add(c => c.AppAssembly, typeof(TaskTimeline).Assembly).Add(c => c.Found, found));
            var page = router.FindComponent<TaskTimeline>();
            // This load crosses the real SignalR hub; allow the same budget as connection setup,
            // rather than bUnit's one-second default under parallel solution-test load.
            page.WaitForAssertion(() =>
            {
                Assert.Contains("Plan 1 · Replaced", page.Find("#task-timeline-heading + p").TextContent);
                Assert.Contains("2026-01-02 00:01:00 UTC", page.Find($"#execution-{repair.Id}").TextContent);
                Assert.Contains("2026-01-02 00:05:00 UTC", page.Find($"#execution-{repair.Id}").TextContent);
                Assert.Contains("2026-01-02 00:10:00 UTC", page.Find($"#execution-{outer.Id}").TextContent);
                Assert.DoesNotContain("Total execution time", page.Markup);
                Assert.Contains("Task review rerun", page.Find($"#execution-{rerun.Id}").TextContent);
                Assert.Contains("Original needs a guard", page.Find($"#review-{verdict}-finding-0").TextContent);
                Assert.Contains("Handoff needs correction", page.Markup);
                Assert.Contains("Replan dispatches (2)", page.Markup);
                Assert.Contains("Failed", page.Find($"section[aria-labelledby=task-timeline-run-context] #execution-{firstDispatch.Id}").TextContent);
                Assert.Single(page.FindAll($"#execution-{firstDispatch.Id}"));
                Assert.Contains("Legacy final acceptance · rejected", page.Find($"#review-{legacyVerdict}").TextContent);
                Assert.Empty(page.FindAll($"#review-{notAcceptance}"));
                Assert.Contains("Persisted replan decisions (1)", page.Markup);
                Assert.Contains("Operator retries (1)", page.Markup);
                var security = Assert.Single(page.FindAll("li"), li => li.TextContent.StartsWith("security · Selected", StringComparison.Ordinal));
                Assert.Contains("No recorded verdict", security.TextContent);
                Assert.Contains("code-quality · approved", page.Find($"#review-{panelVerdict}").TextContent);
                Assert.DoesNotContain("draft-only", page.Markup);
                Assert.DoesNotContain("Replacement-only evidence", page.Markup);
            }, TimeSpan.FromSeconds(15));

            var routingLink = context.Render<ReliabilityCaseTable>(p => p.Add(c => c.Cases, new[] { routingCase }))
                .Find("td:last-child a").GetAttribute("href");
            Assert.Equal($"{oldLink.GetAttribute("href")}#execution-{failedRouting.Id}", routingLink);
            nav.NavigateTo(routingLink!);
            page.WaitForAssertion(() =>
            {
                var target = Assert.Single(page.FindAll($"#execution-{failedRouting.Id}"));
                Assert.Contains($"review-routing · {routingState}", target.TextContent);
                Assert.DoesNotContain("draft-only", page.Markup);
            }, TimeSpan.FromSeconds(15));

            nav.NavigateTo(newLink.GetAttribute("href")!);
            router.WaitForAssertion(() => Assert.Equal(replacement.Number, router.FindComponent<TaskTimeline>().Instance.TaskNumber), TimeSpan.FromSeconds(15));
            var current = router.FindComponent<TaskTimeline>();
            current.WaitForAssertion(() =>
            {
                Assert.Contains($"task #{replacement.Number}", current.Find("h1").TextContent);
                Assert.Contains("Plan 2 · Pending", current.Find("#task-timeline-heading + p").TextContent);
                Assert.Contains("Final-review fix task (round 2)", current.Markup);
                Assert.Contains("Attempt 3", current.Find($"#execution-{replacementOuter.Id}").TextContent);
                Assert.Contains("Replacement-only evidence", current.Markup);
                Assert.DoesNotContain("Original needs a guard", current.Markup);
            }, TimeSpan.FromSeconds(15));
        }
        finally
        {
            await link.StopAsync(CancellationToken.None);
        }

        async Task<AgentExecution> AddRoutingAsync(int round, ExecutionState state, IReadOnlyList<ReviewerRoutingDecision> selections, int? task = null)
        {
            var execution = await store.AddExecutionAsync(run.Id, ReviewerRoutingRound.Stage, "factory", "", task: task);
            await store.AppendOutputAsync(execution.Id, ReviewerRoutingRound.OutputKind,
                JsonSerializer.Serialize(new ReviewerRoutingRound(round, selections)));
            return await store.FinishExecutionAsync(execution.Id, state, 0, 0, null);
        }
    }

    [Fact]
    public async Task Repair_progress_separates_handoff_candidate_verification_and_replacement_owner()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = factory.Store;
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var draft = new TaskDraft("Original", "work", ["AC1"], []);
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1, [draft]));
        var first = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, task.Number);
        var reject = await store.AddExecutionAsync(run.Id, "review", "review", "model", 1, task.Number);
        var finding = new ReviewFinding(RuleSeverity.Must, null, null, null, "Missing activation", "Connect the subscriber", "AC1");
        var sourceReviewId = await store.AddReviewAsync(run.Id, new(1, reject.Id, false, "not implemented", [], [finding], Task: task.Number));
        await store.FinishExecutionAsync(reject.Id, ExecutionState.Succeeded, 1, 1, null);
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "review", "review-rejected", "rejected", "", ["a.cs"]) with
            { ReviewExecutionId = reject.Id, FactoryVerification = [new("unit", true, 0, TimeSpan.Zero)] }, task.Number);
        await store.FinishExecutionAsync(first.Id, ExecutionState.Failed, 1, 1, "rejected");
        var later = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 2, task.Number);
        await ((IRequestPolicyStore)store).SaveRequestPolicyAsync(new(later.Id, true, RequestDispatchEvidence.RunnerReturned, null, []));
        var id = $"R{reject.Id}-B1";
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(2, ReviewCheck.HandoffSource, ReviewCheck.BlockedHandoffReason,
            "blocked", "untrusted explanation", ["a.cs"]) with { ReviewExecutionId = reject.Id, BlockedComparison = "changed", BlockedIds = [id] }, task.Number);
        await store.FinishExecutionAsync(later.Id, ExecutionState.Failed, 1, 1, "blocked");
        var replacements = await store.ReplacePendingTasksAsync(run.Id, 2, [new("Fixture", "set up", [], []),
            draft with { Title = "Activation", AssignedBlockers = [new(id, finding)] }]);
        var owner = Assert.Single(replacements, t => t.Title == "Activation");
        var timeline = (await factory.Http.GetFromJsonAsync<TaskTimelineDto>($"/api/runs/{run.Id}/tasks/{task.Number}/timeline"))!;
        Assert.Equal(new(id, owner.Number, sourceReviewId), Assert.Single(timeline.FindingOwners!));
        var before = Assert.Single(timeline.Events, e => e.Execution?.Id == first.Id).Progress!;
        Assert.Null(before.Prepared);
        Assert.Equal("unknown", before.Dispatch);
        Assert.Equal(1, Assert.Single(before.RecordedChecks).Passed);
        Assert.Equal("rejected", before.ReviewVerdict);
        var after = Assert.Single(timeline.Events, e => e.Execution?.Id == later.Id).Progress!;
        Assert.True(after.Prepared);
        Assert.Equal("runner returned locally", after.Dispatch);
        Assert.Equal([id], after.PriorFindingIds);
        Assert.Equal([id], after.ReportedBlockedIds);
        Assert.Contains("changed since previous", after.Candidate);
        Assert.Empty(after.RecordedChecks); // Don't attribute the preceding green pass to this candidate.
        Assert.Null(after.ReviewVerdict);

        using var context = new BunitContext();
        var state = new FactoryStateStore();
        state.SetConnected("factory", new("test", []));
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<ITaskTimelineSource>(new FixedSource(timeline));
        var page = context.Render<TaskTimeline>(p => p.Add(c => c.RunId, run.Id).Add(c => c.TaskNumber, task.Number));
        Assert.Contains($"task #{owner.Number}", page.Find($"a[href='/runs/{run.Id}/tasks/{owner.Number}']").TextContent);
        var view = page.Find($"#execution-{later.Id} .feedback-progress").TextContent;
        Assert.Contains(id, view);
        Assert.Contains("runner returned locally", view);
        Assert.Contains("checks in attempt feedback: unknown", view);
        Assert.Contains("Individual finding resolution is not recorded", view);

        var fixedOuter = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, owner.Number);
        var approval = await store.AddExecutionAsync(run.Id, "review", "review", "model", 1, owner.Number);
        await store.AddReviewAsync(run.Id, new(1, approval.Id, true, "approved", [], [], Task: owner.Number));
        await store.FinishExecutionAsync(approval.Id, ExecutionState.Succeeded, 1, 1, null);
        await store.FinishExecutionAsync(fixedOuter.Id, ExecutionState.Succeeded, 1, 1, null);
        await store.SetTaskDoneAsync(run.Id, owner.Number, "candidate-b", ["a.cs"]);
        var fixedTask = (await factory.Http.GetFromJsonAsync<TaskTimelineDto>($"/api/runs/{run.Id}/tasks/{owner.Number}/timeline"))!;
        var approved = Assert.Single(fixedTask.Events, e => e.Execution?.Id == fixedOuter.Id).Progress!;
        Assert.Equal([id], approved.PriorFindingIds);
        Assert.Equal("approved", approved.ReviewVerdict);
        Assert.Equal("candidate-b", fixedTask.CommittedCandidate);
        Assert.Equal("unknown", approved.Dispatch); // A later approval does not manufacture a missing receipt.
        Assert.Empty(approved.RecordedChecks);
    }

    [Fact]
    public async Task Reused_attempt_number_does_not_transfer_evidence_between_outer_executions()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var store = factory.Store;
        var run = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var task = Assert.Single(await store.AddTasksAsync(run.Id, 1, [new("Repair", "work", [], [])]));
        var interrupted = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, task.Number);
        await ((IRequestPolicyStore)store).SaveRequestPolicyAsync(new(interrupted.Id, true, RequestDispatchEvidence.IntentRecorded, null, []));
        await store.FinishExecutionAsync(interrupted.Id, ExecutionState.Limited, 0, 0, null);
        var resumed = await store.AddExecutionAsync(run.Id, "implement", "implement", "model", 1, task.Number);
        await store.AddFeedbackAsync(run.Id, "implement", AttemptFeedback.Create(1, "verify", "exit-code", "failed", "", ["a.cs"]) with
            { FactoryVerification = [new("unit", false, 1, TimeSpan.Zero)] }, task.Number);
        var timeline = (await factory.Http.GetFromJsonAsync<TaskTimelineDto>($"/api/runs/{run.Id}/tasks/{task.Number}/timeline"))!;
        var outer = timeline.Events.Where(e => e.Kind == TaskTimelineEventKind.OuterImplement).ToArray();
        Assert.Equal(2, outer.Length);
        Assert.Contains("dispatch unconfirmed", Assert.Single(outer, e => e.Id == interrupted.Id).Progress!.Dispatch);
        Assert.Equal("unknown", Assert.Single(outer, e => e.Id == resumed.Id).Progress!.Dispatch);
        Assert.All(outer, e => { Assert.Empty(e.Progress!.RecordedChecks); Assert.Equal("unknown", e.Progress.Candidate); });
        Assert.Single(timeline.Events, e => e.Feedback?.Reason == "exit-code"); // Remains visible as a task-level event.
    }

    private sealed class FixedSource(TaskTimelineDto timeline) : ITaskTimelineSource
    {
        public Task<TaskTimelineDto?> GetTaskTimelineAsync(TaskTimelineQuery query, long connectionGeneration, CancellationToken cancellationToken) => Task.FromResult<TaskTimelineDto?>(timeline);
    }

    [Fact]
    public async Task Lookup_does_not_read_another_tasks_rows_or_coerce_fractional_identity()
    {
        await using var factory = await TestFactory.StartAsync(new FakeAgentRunner(), startScheduler: false);
        var run = await factory.SeedRunAsync(RunState.Failed, repo: "repo");
        var tasks = await factory.Store.AddTasksAsync(run.Id, 1, [new("First", "", [], []), new("Second", "", [], [])]);
        var other = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: tasks[1].Number);
        await ExecuteAsync(factory, "UPDATE executions SET state = 'unreadable' WHERE id = $id", other.Id);
        var fractional = await factory.Store.AddExecutionAsync(run.Id, "implement", "implement", "model", task: tasks[0].Number);
        await ExecuteAsync(factory, "UPDATE executions SET task = 1.5 WHERE id = $id", fractional.Id);
        var otherRun = await factory.SeedRunAsync(RunState.Stopped, repo: "repo");
        var foreignTask = Assert.Single(await factory.Store.AddTasksAsync(otherRun.Id, 1, [new("First", "", [], [])]));
        Assert.Equal(tasks[0].Number, foreignTask.Number);
        var foreignExecution = await factory.Store.AddExecutionAsync(otherRun.Id, "implement", "implement", "model", task: foreignTask.Number);
        await ExecuteAsync(factory, "UPDATE executions SET state = 'unreadable' WHERE id = $id", foreignExecution.Id);
        var timeline = Assert.IsType<TaskTimelineDto>(await factory.Http.GetFromJsonAsync<TaskTimelineDto>(
            $"/api/runs/{run.Id}/tasks/{tasks[0].Number}/timeline"));
        Assert.Empty(timeline.Events);
        using var invalid = await factory.Http.GetAsync($"/api/runs/{run.Id}/tasks/0/timeline");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var missing = await factory.Http.GetAsync($"/api/runs/{run.Id}/tasks/999/timeline");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public void Connected_failure_clears_loading_and_allows_reload_of_the_same_task()
    {
        using var context = new BunitContext();
        var state = new FactoryStateStore();
        state.SetConnected("factory", new("test", []));
        var target = new TaskTimelineQuery(3, 5);
        var source = new FailOnceTimelineSource(target);
        context.Services.AddSingleton(state);
        context.Services.AddSingleton<ITaskTimelineSource>(source);
        var page = context.Render<TaskTimeline>(p => p.Add(c => c.RunId, target.RunId).Add(c => c.TaskNumber, target.TaskNumber));
        Assert.Equal("Could not load the task timeline.", page.Find("[role=alert]").TextContent);
        page.Find("button").Click();
        Assert.Equal(2, source.Calls);
        Assert.Equal("Recovered task", page.Find("#task-timeline-heading").TextContent);
        Assert.Contains("No recorded events for this task.", page.Markup);
        Assert.Empty(page.FindAll("[role=alert]"));
    }

    private sealed class FailOnceTimelineSource(TaskTimelineQuery target) : ITaskTimelineSource
    {
        public int Calls { get; private set; }

        public Task<TaskTimelineDto?> GetTaskTimelineAsync(TaskTimelineQuery query, long connectionGeneration, CancellationToken cancellationToken)
        {
            Assert.Equal(target, query);
            Calls++;
            return Calls == 1 ? Task.FromException<TaskTimelineDto?>(new InvalidOperationException("query failed"))
                : Task.FromResult<TaskTimelineDto?>(new(target, "Recovered task", 1, "Pending", null, [], [], [], [], [], []));
        }
    }

    private static Task SetIntervalAsync(TestFactory factory, long id, int start, int end,
        ExecutionState state = ExecutionState.Succeeded) => ExecuteAsync(factory,
        $"UPDATE executions SET started_at = '2026-01-02T00:{start:00}:00Z', finished_at = '2026-01-02T00:{end:00}:00Z', state = '{state}' WHERE id = $id", id);

    private static async Task ExecuteAsync(TestFactory factory, string sql, long? id = null)
    {
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(factory.Directory, "factory.db"), Pooling = false,
        }.ToString());
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (id is not null) cmd.Parameters.AddWithValue("$id", id.Value);
        await cmd.ExecuteNonQueryAsync();
    }
}
