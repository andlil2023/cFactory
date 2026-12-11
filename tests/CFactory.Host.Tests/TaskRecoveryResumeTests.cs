using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryResumeTests : TaskRecoveryTestBase
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Resume_after_restart_preserves_bytes_and_accepted_work_and_delivers_source_feedback(bool providerFailure, bool immediate)
    {
        // A provider interruption does not replan even with shared criteria and budget available.
        await using var h = new Harness(providerFailure, immediate, maxReplans: providerFailure ? 1 : 0);
        var failed = await h.FailAsync();
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage is "replan" or "replan-blocked-pair");
        var request = await h.RequestAsync(failed);
        var source = request.Source;
        var checkpoint = await h.Store.GetTaskCheckpointAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId);
        Assert.NotNull(checkpoint);
        Assert.Equal(providerFailure ? "provider-interruption" : "review-exhaustion", checkpoint.FailureKind);
        var path = failed.WorktreePath!;
        var tracked = File.ReadAllBytes(Path.Combine(path, "seed.txt"));
        var untracked = File.ReadAllBytes(Path.Combine(path, "partial.txt"));
        var head = Harness.Git(path, "rev-parse", "HEAD");
        var done = Assert.Single(await h.Store.ListTasksAsync(failed.Id), t => t.State == TaskState.Done);
        var originalFeedback = await h.Store.ListFeedbackAsync(failed.Id, "implement", source.TaskNumber);
        var latestReview = (await h.Store.ListReviewsAsync(failed.Id)).Where(r => r.Task == source.TaskNumber).MaxBy(r => r.ExecutionId)!;
        await h.ReopenAsync();
        var entries = 0;
        h.OnContinuation = async agent =>
        {
            entries++;
            Assert.Equal(tracked, File.ReadAllBytes(Path.Combine(agent.WorkingDirectory, "seed.txt")));
            Assert.Equal(untracked, File.ReadAllBytes(Path.Combine(agent.WorkingDirectory, "partial.txt")));
            Assert.Equal(head, Harness.Git(agent.WorkingDirectory, "rev-parse", "HEAD"));
            Assert.Equal("accepted\n", File.ReadAllText(Path.Combine(agent.WorkingDirectory, "accepted.txt")));
            var start = agent.Prompt.IndexOf("<task_recovery>", StringComparison.Ordinal) + "<task_recovery>".Length;
            var end = agent.Prompt.IndexOf("</task_recovery>", StringComparison.Ordinal);
            using var data = JsonDocument.Parse(agent.Prompt[start..end]);
            var handoff = data.RootElement;
            Assert.Equal(source.TaskNumber, handoff.GetProperty("TaskNumber").GetInt32());
            Assert.Equal(source.ExecutionId, handoff.GetProperty("ExecutionId").GetInt64());
            Assert.Equal("operator continuation note", handoff.GetProperty("Note").GetString());
            Assert.Equal(originalFeedback.Count, handoff.GetProperty("feedback").GetArrayLength());
            if (immediate) Assert.Empty(handoff.GetProperty("outstandingBlockers").EnumerateArray());
            else
            {
                var blocker = Assert.Single(handoff.GetProperty("outstandingBlockers").EnumerateArray());
                Assert.Equal($"R{latestReview.ExecutionId}-B1", blocker.GetProperty("id").GetString());
                Assert.Equal(providerFailure ? "old blocker" : "remaining blocker", blocker.GetProperty("finding").GetProperty("Problem").GetString());
            }
            Assert.DoesNotContain("advice only", handoff.GetProperty("outstandingBlockers").GetRawText());
            if (providerFailure) Assert.Contains("provider connection interrupted", handoff.GetProperty("Diagnostic").GetString());
            Assert.Equal(JsonSerializer.Serialize(done), JsonSerializer.Serialize(Assert.Single(await h.Store.ListTasksAsync(failed.Id), t => t.State == TaskState.Done)));
            Assert.Equal(1, (await h.Store.ListExecutionsAsync(failed.Id)).Last(e => e.Stage == "implement").Attempt);
        };
        await h.Scheduler.RetryAsync(failed.Id, "operator continuation note", request);
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Succeeded);
        Assert.Equal(1, entries);
        Assert.DoesNotContain("<task_recovery>", Assert.Single(h.FollowingPrompts));
        Assert.Equal(originalFeedback.Select(f => f.Feedback.ToJson()),
            (await h.Store.ListFeedbackAsync(failed.Id, "implement", source.TaskNumber)).Select(f => f.Feedback.ToJson()));
        var tasks = await h.Store.ListTasksAsync(failed.Id);
        Assert.Equal(JsonSerializer.Serialize(done), JsonSerializer.Serialize(tasks[0]));
        Assert.Equal(3, tasks.Count(t => t.State == TaskState.Done));
        Assert.Contains(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "review:acceptance#1");
        Assert.True(h.Commands.Requests.Count >= (immediate ? 3 : providerFailure ? 4 : 5)); // fresh checks for resumed and following work
    }

    [Fact]
    public async Task Explicit_clean_restart_discards_partial_edits_and_replay_cannot_reset_the_winner()
    {
        await using var h = new Harness();
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed, TaskRecoveryMode.Clean);
        var head = Harness.Git(failed.WorktreePath!, "rev-parse", "HEAD");
        await h.ReopenAsync(start: false);
        h.OnContinuation = agent =>
        {
            Assert.Equal("base\n", File.ReadAllText(Path.Combine(agent.WorkingDirectory, "seed.txt")).Replace("\r\n", "\n"));
            Assert.False(File.Exists(Path.Combine(agent.WorkingDirectory, "partial.txt")));
            Assert.Equal("cache\n", File.ReadAllText(Path.Combine(agent.WorkingDirectory, "ignored.txt")));
            Assert.Equal(head, Harness.Git(agent.WorkingDirectory, "rev-parse", "HEAD"));
            Assert.DoesNotContain("<task_recovery>", agent.Prompt);
            Assert.Contains("Developer's note: clean note", agent.Prompt);
            return Task.CompletedTask;
        };
        await h.Scheduler.RetryAsync(failed.Id, "clean note", request);
        File.WriteAllText(Path.Combine(failed.WorktreePath!, "winner.txt"), "winner");
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Equal("winner", File.ReadAllText(Path.Combine(failed.WorktreePath!, "winner.txt")));
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Succeeded);
        Assert.Single(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Theory]
    [InlineData(TaskRecoveryMode.Resume)]
    [InlineData(TaskRecoveryMode.Clean)]
    public async Task Duplicate_requests_and_reopened_replays_cannot_replace_or_reset_twice(TaskRecoveryMode competingMode)
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        async Task<bool> TryAsync(TaskRecoveryRequest choice)
        {
            try { await h.Scheduler.RetryAsync(failed.Id, "race", choice); return true; }
            catch (ProceedRefusedException) { return false; }
        }
        var outcomes = await Task.WhenAll(TryAsync(request), TryAsync(request with { Mode = competingMode }));
        Assert.Single(outcomes, success => success);
        var tasks = await h.Store.ListTasksAsync(failed.Id);
        Assert.Equal(5, tasks.Count);
        Assert.Single(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
        File.WriteAllText(Path.Combine(failed.WorktreePath!, "winner.txt"), "winning continuation");
        await h.ReopenAsync(start: false);
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request with { Mode = TaskRecoveryMode.Clean }));
        Assert.Equal("winning continuation", File.ReadAllText(Path.Combine(failed.WorktreePath!, "winner.txt")));
        // Remove the test's post-queue mutation so that the winning resume can validate normally.
        File.Delete(Path.Combine(failed.WorktreePath!, "winner.txt"));
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Succeeded);
        var executions = await h.Store.ListExecutionsAsync(failed.Id);
        Assert.Single(executions, e => e.Task == 4 && e.Stage == "implement");
        Assert.Single(executions, e => e.Stage == "retry");
    }
}
