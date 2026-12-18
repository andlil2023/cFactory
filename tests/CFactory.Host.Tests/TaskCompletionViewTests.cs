using System.Text.Json;
using Bunit;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Dashboard.Components;
using CFactory.Storage;

namespace CFactory.Host.Tests;

public sealed class TaskCompletionViewTests : BunitContext
{
    private sealed class Observe(IRunStore store) : IRunNotifier
    {
        public List<TaskCompletionDto> Frames { get; } = [];
        public Task RunChangedAsync(Run run) => Task.CompletedTask;
        public Task ExecutionChangedAsync(AgentExecution execution) => Task.CompletedTask;
        public async Task OutputAppendedAsync(long runId, OutputEvent row)
        {
            if (row.Kind != TaskGateObservation.Kind) return;
            var detail = await new DtoMapper().BuildDetailAsync(store, runId);
            Frames.Add(Assert.Single(detail!.TaskCompletion));
        }
    }

    private string Show(TaskCompletionDto task) => Render<TaskCompletionBlock>(p => p
        .Add(c => c.RunId, task.RunId).Add(c => c.Items, [task])).Find("article").TextContent;

    [Fact]
    public async Task Owning_gate_projects_and_renders_each_candidate_and_survives_sqlite_reopen()
    {
        var root = Directory.CreateTempSubdirectory("cf-gate-display-");
        try
        {
            var path = Path.Combine(root.FullName, "test.db");
            long run;
            List<TaskCompletionDto> frames;
            await using (var store = new SqliteRunStore(path, TimeProvider.System))
            {
                await store.InitializeAsync();
                var observer = new Observe(store);
                run = await TaskGoalGateTests.ExerciseAsync(store, observer);
                frames = observer.Frames;
            }
            Assert.Equal(9, frames.Count);
            var checking = frames.Where(f => f.Observation!.Cases.Count == 0 && f.Evidence == "Observed").ToArray();
            Assert.Equal(3, checking.Length);
            Assert.All(checking, frame =>
            {
                Assert.Contains("build: Passed", Show(frame));
                Assert.Contains("Verification is still in progress", Show(frame));
            });
            frames = frames.Except(checking).ToList();
            var rendered = frames.Select(Show).ToArray();
            Assert.Contains("build: Failed", rendered[0]);
            Assert.Contains("CS0136", rendered[0]);
            Assert.Contains("Save(actual: 4) — Failed", rendered[1]);
            Assert.Contains("Save(actual: 4) — Passed", rendered[2]);
            Assert.Contains("Await independent review", rendered[2]);
            Assert.Contains("Independent review: Rejected", rendered[3]);
            Assert.Contains("Assert the persisted value", rendered[3]);
            Assert.Contains(Assert.Single(frames[3].Findings).Id, rendered[4]);
            Assert.DoesNotContain("Independent review: Approved", string.Join(" ", rendered.Take(5)));
            Assert.Contains("Independent review: Approved", rendered[5]);
            Assert.Equal(4, frames.Select(f => f.Observation!.Candidate).Distinct().Count());
            Assert.All(rendered, text =>
            {
                Assert.Contains("AC2", text);
                Assert.Contains("Planned observation (not a result): AC1: Save 4", text);
                Assert.DoesNotContain("unowned goal", text);
                Assert.DoesNotContain("Done; tests pass", text);
            });
            await using var reopened = new SqliteRunStore(path, TimeProvider.System);
            await reopened.InitializeAsync();
            var detail = await new DtoMapper().BuildDetailAsync(reopened, run);
            var done = Assert.Single(detail!.TaskCompletion);
            Assert.Equal("Task complete", done.State);
            Assert.Empty(done.Actions);
            Assert.Empty(done.Findings);
            Assert.Equal("Approved", done.Review);
            Assert.NotNull(Assert.Single(detail.Tasks!).CommitSha);
            Assert.Equal(frames.Last().Observation!.Candidate, done.Observation!.Candidate);
            Assert.DoesNotContain(detail.Output, o => o.Kind == TaskGateObservation.Kind);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Paused_repair_retains_candidate_and_real_dispatch_limits_across_reopen(bool stop)
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false, investigate: false, maxAttempts: 1, maxReplans: 0);
        h.Config.Models["implement"] = "basic";
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "specialist";
        h.Workspaces.ChangedFiles = [["boundary.cs"]];
        var edits = 0;
        h.Runner.Handler = async (call, _, ct) =>
        {
            var request = call.Request;
            var file = Path.Combine(request.WorkingDirectory, "boundary.cs");
            if (++edits == 1)
            {
                Directory.CreateDirectory(request.WorkingDirectory);
                await File.WriteAllTextAsync(file, "original change", ct);
                return new(true, null, 0, 0, "Tried the input boundary");
            }
            Assert.Equal("original change", await File.ReadAllTextAsync(file, ct));
            Assert.Contains("verification repair pass", request.Prompt);
            Assert.Equal(ToolProfile.WorktreeEdit, request.Tools);
            if (edits == 2) return new(false, "usage limited", 0, 0, null, true);
            return new(true, null, 0, 0, "Checked the independent failure path");
        };
        h.Commands.On("check", [.. Enumerable.Range(1, 4).Select(n => FakeCommand.Fail(1,
            "  Failed N.Tests.Boundary(value: 2) [1 s]", " Error Message:", $"Failure{n}Exception"))]);
        var run = await h.ExecuteAsync(RunState.Paused);
        await h.ReopenAsync(c => c with { MaxAttempts = 4, MaxVerifyRepairs = 7 });
        await h.StartLoopAsync();
        if (stop)
        {
            Assert.True(await h.Scheduler.StopAsync(run.Id));
            Assert.Equal(2, edits);
            Assert.Equal(RunState.Stopped, (await h.Store.GetRunAsync(run.Id))!.State);
            Assert.Null(await h.Store.GetPassHistoryAsync(run.Id, 1));
        }
        else
        {
            await h.Scheduler.ResumeAsync(run.Id);
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            Assert.Equal(["basic", "basic", "basic", "specialist"], h.Runner.Requests.Select(r => r.Model));
            Assert.Contains("Tried the input boundary", h.Runner.Requests[2].Prompt);
            Assert.Contains("boundary.cs", h.Runner.Requests[2].Prompt);
            Assert.Contains("1 further verification repairs", h.Runner.Requests[2].Prompt);
            Assert.Contains("Change strategy", h.Runner.Requests[3].Prompt);
            Assert.Equal(3, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "implement-repair"));
            var detail = (await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!;
            var task = Assert.Single(detail.TaskCompletion);
            Assert.Contains("Factory budget exhausted", Show(task));
            Assert.Equal(1, task.Observation!.Limit);
        }
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.Empty(await h.Store.ListReviewsAsync(run.Id));
    }

    [Fact]
    public async Task Parked_dependency_reaches_the_run_page_without_dispatch_or_approval()
    {
        await using var h = new AutomaticFinalReviewRepairTests.Harness(enabled: false, investigate: false);
        await h.Store.InitializeAsync();
        var run = await h.Scheduler.SubmitAsync("text", "schema", "Use the published API", "r");
        await h.Store.AddTasksAsync(run.Id, 1, [new("Use API", "", ["AC1"], [], BlockedOn: "schema approval",
            BlockedReason: "The server team must publish the API.")]);
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Blocked);
        var task = Assert.Single((await new DtoMapper().BuildDetailAsync(h.Store, run.Id))!.TaskCompletion);
        var text = Show(task);
        Assert.Contains("External decision needed", text);
        Assert.Contains("The server team must publish the API.", text);
        Assert.DoesNotContain("budget exhausted", text);
        Assert.Empty(h.Runner.Requests);
        Assert.Empty(h.Workspaces.CommitMessages);
        Assert.Null(task.Observation);
    }

    [Fact]
    public async Task External_dependency_exhaustion_and_superseded_evidence_are_distinct_and_run_local()
    {
        var store = new InMemoryRunStore();
        var run = await store.AddRunAsync("text", "one", PbiSnapshot.Create("PBI"));
        var other = await store.AddRunAsync("text", "two", PbiSnapshot.Create("other"));
        await store.AddTasksAsync(run.Id, 1, [new("work", "", ["AC1"], []), new("blocked", "", [], [], BlockedOn: "schema approval")]);
        await store.AddTasksAsync(other.Id, 1, [new("legacy", "", ["AC9"], [])]);
        await store.SetTaskStateAsync(run.Id, 2, TaskState.Blocked);
        await store.SetTaskStateAsync(run.Id, 1, TaskState.Failed);
        var edit = await store.AddExecutionAsync(run.Id, "implement", "implement", "script", 1, 1);
        await store.AppendOutputAsync(edit.Id, "text", "private provider payload");
        var failure = new TaskGateObservation(run.Id, 1, 1, edit.Id, 1, 1, "candidate-a", "exhausted", "exit-code", "CS1234",
            [new("build", false, 1)], [], 0);
        await store.AppendOutputAsync(edit.Id, TaskGateObservation.Kind, JsonSerializer.Serialize(failure));
        await store.FinishExecutionAsync(edit.Id, ExecutionState.Failed, 0, 0, "private provider payload");
        var mapper = new DtoMapper();
        var tasks = (await mapper.BuildDetailAsync(store, run.Id))!.TaskCompletion;
        Assert.Contains("Factory budget exhausted", Show(tasks[0]));
        Assert.Contains("External decision needed", Show(tasks[1]));
        Assert.Contains("schema approval", Show(tasks[1]));
        Assert.DoesNotContain("private provider payload", JsonSerializer.Serialize(tasks));
        await store.SetTaskStateAsync(run.Id, 1, TaskState.Running);
        await store.AddExecutionAsync(run.Id, "implement", "implement", "script", 2, 1);
        var current = (await mapper.BuildDetailAsync(store, run.Id))!.TaskCompletion[0];
        Assert.Contains("Work remaining", Show(current));
        Assert.Contains("Evidence: Stale", Show(current));
        Assert.DoesNotContain("Factory budget exhausted", Show(current));
        var legacy = Assert.Single((await mapper.BuildDetailAsync(store, other.Id))!.TaskCompletion);
        Assert.Contains("Evidence: Unknown", Show(legacy));
        Assert.DoesNotContain("candidate-a", Show(legacy));
        Assert.Contains("AC9", Show(legacy));

        await store.AddFeedbackAsync(other.Id, "implement", AttemptFeedback.Create(1, ReviewFeedback.Source,
            ReviewFeedback.Reason, "rejected", "untrusted prior answer", []) with { ReviewExecutionId = 9999 }, 1);
        var missing = Assert.Single((await mapper.BuildDetailAsync(store, other.Id))!.TaskCompletion);
        Assert.Contains("Restore the missing or ambiguous review source", Show(missing));
        Assert.DoesNotContain("untrusted prior answer", Show(missing));
        Assert.Empty(missing.Findings);
    }
}
