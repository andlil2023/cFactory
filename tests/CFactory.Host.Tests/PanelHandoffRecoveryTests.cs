using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Workspaces.Tests;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed partial class AutomaticFinalReviewRepairTests
{
    private static async Task<(Run Run, TaskRecoverySource Source, WorkspaceCheckpoint Workspace, string Candidate)> FailPanelHandoffAsync(
        Harness h, TempRepo repo, bool automatic, bool verificationRepair)
    {
        if (verificationRepair)
            h.Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "compiler failed"), FakeCommand.Pass());
        ScriptPanel(h, async (request, edit) =>
        {
            if (request.Tools == ToolProfile.WorktreeRead)
                return Reply(verificationRepair ? PanelReply.Success(request)! : "still malformed");
            await File.WriteAllTextAsync(Path.Combine(request.WorkingDirectory, "new.cs"), $"untracked {edit}\n");
            return Reply("malformed");
        }, git: true);

        var run = await h.ExecuteAsync(automatic ? RunState.Failed : RunState.ReviewFailed);
        if (!automatic)
        {
            var panel = await h.Store.ListReviewsAsync(run.Id);
            var quality = Assert.Single(panel, r => r.Reviewer == "code-quality");
            var acceptance = Assert.Single(panel, r => r.Reviewer == "acceptance");
            await h.Scheduler.FixAsync(run.Id, [$"{quality.Id}:1", $"{acceptance.Id}:criterion:AC2"], false, "Only the second finding");
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        }

        await h.ReopenAsync();
        run = (await h.Store.GetRunAsync(run.Id))!;
        var source = Assert.IsType<TaskRecoverySource>(await TaskRecoveryPlan.SourceAsync(h.Store, run));
        var checkpoint = Assert.IsType<TaskCheckpoint>(await h.Store.GetTaskCheckpointAsync(run.Id, source.Plan, source.TaskNumber, source.ExecutionId));
        Assert.Equal(TaskCheckpoint.HandoffKind, checkpoint.FailureKind);
        Assert.Equal(run.CommitSha, checkpoint.Workspace.Head);
        var candidate = await Candidate(repo, run);
        Assert.Contains(checkpoint.Workspace.Tree, candidate);
        Assert.Equal(verificationRepair ? "change 3\n" : "change 2\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "a.cs")));
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Task == source.TaskNumber).ToArray();
        Assert.Equal(verificationRepair ? new[] { "implement", "handoff-correction", "implement-repair" }
            : ["implement", "handoff-correction"], executions.Select(e => e.Stage));
        Assert.Equal((source.ExecutionId, ExecutionState.Failed), (executions[0].Id, executions[0].State));
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", source.TaskNumber);
        Assert.Equal("handoff-correction-requested", feedback[0].Feedback.Reason);
        if (verificationRepair) Assert.Equal("verify", feedback[1].Feedback.Source);
        Assert.Equal("handoff-correction-exhausted", feedback[^1].Feedback.Reason);
        Assert.Equal(verificationRepair ? 2 : 1, h.Commands.Requests.Count);
        return (run, source, checkpoint.Workspace, candidate);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    public async Task Panel_handoff_recovery_rechecks_the_same_edits_before_independent_rereview(
        bool automatic, bool verificationRepair, bool rejectDispute)
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(enabled: automatic, persistent: rejectDispute, gitRepo: repo.Path);
        var (run, source, workspace, candidate) = await FailPanelHandoffAsync(h, repo, automatic, verificationRepair);
        var history = await RetryHistory(h, run.Id);
        var before = h.Runner.Requests.Count;
        var original = h.Runner.Handler!;
        string? atDispatch = null;
        h.Runner.Handler = async (call, index, ct) =>
        {
            if (call.Request.Role != "implement") return await original(call, index, ct);
            atDispatch = await Candidate(repo, run);
            return Reply(PanelReply.Success(call.Request, dispute: rejectDispute)!);
        };
        var checks = new List<int>();
        h.Commands.OnRun = _ => checks.Add(h.Runner.Requests.Count);
        await h.Scheduler.RetryAsync(run.Id, "Report the retained edits", new TaskRecoveryRequest(TaskRecoveryMode.Handoff, source));
        await h.ReopenAsync();
        Assert.Equal(before, h.Runner.Requests.Count);
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, rejectDispute ? RunState.ReviewFailed : RunState.Succeeded);
        await h.ReopenAsync();

        Assert.Equal(candidate, atDispatch);
        var calls = h.Runner.Requests.Skip(before).ToArray();
        Assert.Equal(["implement", "review", "panel", "panel"], calls.Select(r => IsPanel(r) ? "panel" : r.Role));
        Assert.Equal(before + 1, Assert.Single(checks)); // fresh check between the read-only answer and independent task review
        Assert.All(h.Commands.CommandLines, line => Assert.Equal("check", line));
        var handoff = calls[0];
        Assert.Equal(run.WorktreePath, handoff.WorkingDirectory);
        Assert.Equal(ToolProfile.WorktreeRead, handoff.Tools);
        Assert.Empty(handoff.AllowedCommands);
        Assert.Empty(handoff.QuickCheckNames);
        Assert.Null(handoff.RunQuickCheck);
        Assert.Null(handoff.RunTrackedQuickCheck);
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var quality = Assert.Single(reviews, r => r.Round == 1 && r.Reviewer == "code-quality");
        var acceptance = Assert.Single(reviews, r => r.Round == 1 && r.Reviewer == "acceptance");
        var ids = PanelReply.Ids(handoff);
        Assert.Equal(automatic ? new[] { $"{quality.Id}:0", $"{quality.Id}:1" } : [$"{quality.Id}:1"], ids);
        var attempts = h.Runner.Requests.Take(before).Where(r => r.Role == "implement").Skip(1).ToArray();
        Assert.Equal(verificationRepair ? 3 : 2, attempts.Length);
        Assert.All(attempts, r => Assert.Equal(ids, PanelReply.Ids(r)));
        foreach (var request in calls.Take(2))
            AssertRequestEvidence(request.Prompt, automatic ? [(quality, 0), (quality, 1)] : [(quality, 1)], [acceptance]);
        Assert.Contains(rejectDispute ? "\"status\":\"disputed\"" : "\"status\":\"addressed\"", calls[1].Prompt);

        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Replaced, tasks.Single(t => t.Number == source.TaskNumber).State);
        var replacement = Assert.Single(tasks, t => t.FixRound == 1 && t.State == TaskState.Done);
        Assert.NotNull(replacement.CommitSha);
        Assert.Equal(workspace.Head, repo.Git("rev-parse", replacement.CommitSha + "^"));
        Assert.Equal(workspace.Tree, repo.Git("rev-parse", replacement.CommitSha + "^{tree}"));
        var executions = await h.Store.ListExecutionsAsync(run.Id);
        Assert.Single(executions, e => e.Stage == "retry");
        Assert.Single(executions, e => e.Stage == "handoff-correction");
        var recovered = executions.Where(e => e.Task == replacement.Number).ToArray();
        Assert.Equal(["implement", "review", "commit"], recovered.Select(e => e.Stage));
        Assert.True(Assert.Single(reviews, r => r.Task == replacement.Number).Approved);
        var rereviews = reviews.Where(r => r.Round == 2).ToArray();
        Assert.Equal(["acceptance", "code-quality"], rereviews.Select(r => r.Reviewer).Order());
        Assert.All(rereviews, r => Assert.True(r.ExecutionId > recovered[^1].Id));
        Assert.Equal(!rejectDispute, rereviews.Single(r => r.Reviewer == "code-quality").Approved);
        Assert.Single(await h.Store.ListReviewDecisionsAsync(run.Id));
        var after = await RetryHistory(h, run.Id);
        foreach (var row in history) Assert.Equal(row.Value, after[row.Key]);
    }

    [Fact]
    public async Task Panel_handoff_recovery_preserves_the_panel_and_later_task_review_blockers_together()
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(gitRepo: repo.Path, repairFailure: "review", maxAttempts: 2);
        h.Config.Models[FactoryConfig.ImplementEscalationKey] = "strong";
        ScriptPanel(h, (request, edit) => Task.FromResult(Reply(edit == 1 ? PanelReply.Success(request)! : "malformed")), git: true);
        var run = await h.ExecuteAsync(RunState.Failed);
        await h.ReopenAsync();
        var key = Assert.IsType<TaskRecoverySource>(await TaskRecoveryPlan.SourceAsync(h.Store, run));
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var panel = Assert.Single(reviews, r => r.Reviewer == "code-quality");
        var task = Assert.Single(reviews, r => r.Task == key.TaskNumber);
        string[] expected = [$"{panel.Id}:0", $"{panel.Id}:1", $"R{task.ExecutionId}-B1", $"R{task.ExecutionId}-B2"];
        Assert.Equal(expected, PanelReply.Ids(h.Runner.Requests[^1]));
        var before = h.Runner.Requests.Count;
        var normal = h.Runner.Handler!;
        h.Runner.Handler = (call, index, ct) => call.Request.Role == "implement"
            ? Task.FromResult(Reply(PanelReply.Success(call.Request)!)) : normal(call, index, ct);
        await h.Scheduler.RetryAsync(run.Id, null, new TaskRecoveryRequest(TaskRecoveryMode.Handoff, key));
        await h.ReopenAsync();
        await h.StartLoopAsync();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Succeeded);
        var calls = h.Runner.Requests.Skip(before).ToArray();
        Assert.Equal(["implement", "review", "panel", "panel"], calls.Select(r => IsPanel(r) ? "panel" : r.Role));
        Assert.Equal((ToolProfile.WorktreeRead, "strong"), (calls[0].Tools, calls[0].Model));
        Assert.Equal(expected, PanelReply.Ids(calls[0]));
        Assert.All(expected, id => Assert.Contains(id, calls[1].Prompt));
        Assert.Single(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "handoff-correction");
    }

    [Fact]
    public async Task Panel_handoff_recovery_refuses_a_missing_manual_assignment_at_selection()
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(enabled: false, gitRepo: repo.Path);
        var (run, source, _, candidate) = await FailPanelHandoffAsync(h, repo, automatic: false, verificationRepair: false);
        var feedback = await h.Store.ListFeedbackAsync(run.Id, "implement", source.TaskNumber);
        await SeedRetryCase(h, run.Id, source.TaskNumber, feedback[^1].Feedback, "assignment");
        var request = new TaskRecoveryRequest(TaskRecoveryMode.Handoff, source);
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(run.Id, null, request));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "retry");
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(run.Id))!.State);
        Assert.Equal(candidate, await Candidate(repo, run));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("replacement")]
    [InlineData("untracked")]
    public async Task Panel_handoff_recovery_refuses_changes_between_selection_and_dispatch(string changed)
    {
        using var repo = new TempRepo("a.cs");
        repo.Git("remote", "add", "origin", repo.Path);
        await using var h = new Harness(gitRepo: repo.Path);
        var (run, source, _, candidate) = await FailPanelHandoffAsync(h, repo, automatic: true, verificationRepair: false);
        var before = h.Runner.Requests.Count;
        await h.Scheduler.RetryAsync(run.Id, null, new TaskRecoveryRequest(TaskRecoveryMode.Handoff, source));
        var replacement = Assert.Single(await h.Store.ListTasksAsync(run.Id), t => t.State == TaskState.Pending);
        if (changed == "untracked")
        {
            File.WriteAllText(Path.Combine(run.WorktreePath!, "new.cs"), "operator change\n");
            candidate = await Candidate(repo, run);
        }
        else
        {
            // Both mutations leave a valid, resolvable assignment, but not the one the operator selected.
            await using var db = new SqliteConnection($"Data Source={h.DatabasePath}");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = changed == "source"
                ? "UPDATE panel_repair_assignments SET criterion_context='[]' WHERE run_id=$run AND task_number=$task"
                : "UPDATE panel_repair_assignments SET findings=json_remove(findings, '$[0]') WHERE run_id=$run AND task_number=$task";
            cmd.Parameters.AddWithValue("$run", run.Id);
            cmd.Parameters.AddWithValue("$task", changed == "source" ? source.TaskNumber : replacement.Number);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        await h.ReopenAsync();
        await h.StartLoopAsync();
        await h.WaitForStateOccurrenceAsync(run.Id, RunState.Failed, 2);
        Assert.Equal(before, h.Runner.Requests.Count);
        Assert.Single(h.Commands.Requests);
        Assert.Equal(candidate, await Candidate(repo, (await h.Store.GetRunAsync(run.Id))!));
        Assert.Null((await h.Store.ListTasksAsync(run.Id)).Single(t => t.Number == replacement.Number).CommitSha);
        Assert.DoesNotContain(await h.Store.ListReviewsAsync(run.Id), r => r.Task == replacement.Number || r.Round == 2);
    }
}
