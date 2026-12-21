using System.Text.Json;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

public sealed class HandoffOnlyRecoveryTests
{
    private const string Investigation = """
        {"summary":"Save records","criteria":[{"id":"AC1","text":"Saved records reload intact","check":"review"}],
         "gaps":[],"tasks":[{"title":"Save","description":"Persist records","criteria":["AC1"]}]}
        """;
    private const string Rejection = """
        {"summary":"Reload fails","findings":[
          {"severity":"must","problem":"Missing name","origin":"regression","regression":{"trigger":"Save a name","failure":"Reload returns an empty name"}},
          {"severity":"must","problem":"Missing total","origin":"regression","regression":{"trigger":"Save a total","failure":"Reload returns zero"}}]}
        """;
    private static string StillFails(string id) => JsonSerializer.Serialize(new
    {
        summary = "The disputed regression remains",
        findings = new[] { new { severity = "must", problem = "Name still missing", origin = "unresolved", priorBlockerId = id,
            unresolved = new { trigger = "Save and reload a name", failure = "The name is still empty" } } }
    });
    private const string Approval = """{"summary":"Inspected records","findings":[]}""";
    private const string PanelApproval = """
        {"summary":"Accepted","criteria":[{"id":"AC1","met":true,"reason":"Both fields reload"}],"findings":[]}
        """;

    private sealed record Source(Run Run, TaskRecoveryRequest Request, long ReviewId, int Calls)
    {
        public string Tracked => Path.Combine(Run.WorktreePath!, "seed.txt");
        public string Untracked => Path.Combine(Run.WorktreePath!, "record.txt");
        public string[] Ids => [$"R{ReviewId}-B1", $"R{ReviewId}-B2"];
    }

    private static AgentResult Answer(string text) => new(true, null, 1, 1, text);

    private static string Claims(IEnumerable<string> ids, string status = "addressed") => JsonSerializer.Serialize(new
    {
        dispositions = ids.Select(id => new { id, status, change = "Persist both fields", reference = "record.txt: name and total",
            justification = "The stored record already contains both fields", impediment = "Operator schema decision required" })
    });

    private static JsonElement Block(string prompt, string name)
    {
        Assert.Contains($"<{name}>", prompt);
        using var doc = JsonDocument.Parse(prompt.Split($"<{name}>")[1].Split($"</{name}>")[0]);
        return doc.RootElement.Clone();
    }

    private static string[] Ids(JsonElement entries) => entries.EnumerateArray().Select(e => e.GetProperty("id").GetString()!).ToArray();

    private static async Task<Source> FailAndReopenAsync(TaskRecoveryHarness h, bool innerRepair = false)
    {
        var investigate = h.Config.Repos["r"].Investigate;
        var verify = h.Config.Repos["r"].Verify.Count > 0;
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = verify };
        if (innerRepair) h.Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "record format incorrect"), FakeCommand.Pass());
        h.Runner.Handler = (call, index, _) =>
        {
            var request = call.Request;
            if (request.Role == "investigate") return Task.FromResult(Answer(Investigation));
            if (request.Role == "review") return Task.FromResult(Answer(Rejection));
            if (request.Tools == ToolProfile.WorktreeRead) return Task.FromResult(Answer("still not JSON"));
            var path = Path.Combine(request.WorkingDirectory, "seed.txt");
            if (index == (investigate ? 1 : 0))
            {
                File.WriteAllText(path, "first draft\n");
                return Task.FromResult(Answer("initial implementation"));
            }
            if (innerRepair && index == 3)
            {
                File.WriteAllText(path, "wrong format\n");
                return Task.FromResult(Answer(Claims(Ids(Block(request.Prompt, "task_review_checklist")))));
            }
            File.WriteAllText(path, "repaired\n");
            File.WriteAllText(Path.Combine(request.WorkingDirectory, "record.txt"), "name and total\n");
            return Task.FromResult(Answer("malformed repair handoff"));
        };
        var run = await h.FailAsync();
        await h.ReopenAsync();
        var request = (await h.RequestAsync(run)) with { Mode = TaskRecoveryMode.Handoff };
        var key = request.Source;
        var checkpoint = await h.Store.GetTaskCheckpointAsync(run.Id, key.Plan, key.TaskNumber, key.ExecutionId);
        Assert.NotNull(checkpoint);
        Assert.Equal(TaskCheckpoint.HandoffKind, checkpoint.FailureKind);
        Assert.Equal(h.Workspaces.Head, checkpoint.Workspace.Head);
        var review = Assert.Single(await h.Store.ListReviewsAsync(run.Id));
        Assert.False(review.Approved);
        var source = new Source(run, request, review.ExecutionId, h.Runner.Calls.Count);
        string[] stages = innerRepair
            ? ["investigate", "implement", "review", "implement", "implement-repair", "handoff-correction"]
            : ["investigate", "implement", "review", "implement", "handoff-correction"];
        var executions = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Role != "factory").ToArray();
        if (!investigate) stages = stages[1..];
        Assert.Equal(stages, executions.Select(e => e.Stage));
        Assert.Equal(stages.Length, source.Calls);
        var failed = executions.Last(e => e.Stage == "implement");
        Assert.Equal(key.ExecutionId, failed.Id);
        Assert.Equal(ExecutionState.Failed, failed.State);
        Assert.Equal(source.Ids, Ids(Block(h.Runner.Requests[^1].Prompt, "task_review_checklist")));
        Assert.Equal(!verify ? 0 : innerRepair ? 2 : 1, h.Commands.Requests.Count);
        Assert.Empty(h.Workspaces.Commits);
        return source;
    }

    private static async Task<int> SelectAndReopenAsync(TaskRecoveryHarness h, Source source)
    {
        var id = source.Run.Id;
        var queued = await h.Scheduler.RetryAsync(id, null, source.Request);
        Assert.Equal(RunState.Queued, queued!.State);
        await h.ReopenAsync();
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null, source.Request));
        Assert.Equal(source.Calls, h.Runner.Calls.Count);
        var tasks = await h.Store.ListTasksAsync(id);
        Assert.Equal([TaskState.Replaced, TaskState.Pending], tasks.Select(t => t.State));
        var replacement = tasks[1].Number;
        var saved = await h.Store.GetTaskRecoveryHandoffAsync(id, replacement);
        Assert.Equal(source.Request.Source.ExecutionId, saved!.Checkpoint.ExecutionId);
        return replacement;
    }

    private static void AssertReadOnly(AgentRequest request, Source source)
    {
        Assert.Equal(("implement", ToolProfile.WorktreeRead), (request.Role, request.Tools));
        Assert.Equal(source.Run.WorktreePath, request.WorkingDirectory);
        Assert.Empty(request.AllowedCommands);
        Assert.Empty(request.QuickCheckNames);
        Assert.Null(request.RunQuickCheck);
        Assert.Null(request.RunTrackedQuickCheck);
        Assert.Equal(source.Ids, Ids(Block(request.Prompt, "task_review_checklist")));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("inner-repair")]
    [InlineData("provider-error")]
    [InlineData("malformed")]
    [InlineData("incomplete")]
    [InlineData("blocked")]
    [InlineData("unfinished")]
    [InlineData("changed-during-response")]
    [InlineData("check-failed")]
    [InlineData("dispute-rejected")]
    public async Task Replacement_is_read_only_once_and_only_freshly_verified_and_reviewed_work_commits(string outcome)
    {
        await using var h = new TaskRecoveryHarness(maxReplans: 1, maxVerifyRepairs: 2);
        var source = await FailAndReopenAsync(h, outcome == "inner-repair");
        var id = source.Run.Id;
        var replacement = await SelectAndReopenAsync(h, source);
        var order = new List<string>();
        h.Commands.OnRun = command => order.Add(h.Workspaces.Commits.Count == 0 ? command.FileName : "committed:" + command.FileName);
        if (outcome == "check-failed") h.Commands.On("check", FakeCommand.Fail(1, "fresh check failed"));
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            var panel = request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal);
            order.Add(panel ? "panel" : request.Role);
            if (panel) return Task.FromResult(Answer(PanelApproval));
            if (request.Role == "review") return Task.FromResult(Answer(outcome == "dispute-rejected" ? StillFails(source.Ids[0]) : Approval));
            if (outcome == "provider-error") return Task.FromResult(new AgentResult(false, "provider disconnected", 0, 0));
            if (outcome == "changed-during-response") File.WriteAllText(source.Untracked, "operator edit\n");
            return Task.FromResult(Answer(outcome switch
            {
                "malformed" => "not JSON",
                "incomplete" => Claims(source.Ids.Take(1)),
                "blocked" or "unfinished" => Claims(source.Ids, outcome),
                "dispute-rejected" => Claims(source.Ids, "disputed"),
                _ => Claims(source.Ids)
            }));
        };
        var success = outcome is "success" or "inner-repair";
        h.Start();
        await h.Notifier.WaitForRunStateAsync(id, success ? RunState.Succeeded : RunState.Failed);
        await h.ReopenAsync();
        string[] expected = outcome switch
        {
            "success" or "inner-repair" => ["implement", "check", "review", "committed:check", "panel"],
            "dispute-rejected" => ["implement", "check", "review"],
            "check-failed" => ["implement", "check"],
            _ => ["implement"]
        };
        Assert.Equal(expected, order);
        var requests = h.Runner.Requests.Skip(source.Calls).ToArray();
        AssertReadOnly(requests[0], source);
        Assert.All(requests, r => Assert.Equal(ToolProfile.WorktreeRead, r.Tools));
        Assert.Equal("repaired\n", File.ReadAllText(source.Tracked));
        Assert.Equal(outcome == "changed-during-response" ? "operator edit\n" : "name and total\n", File.ReadAllText(source.Untracked));
        var executions = await h.Store.ListExecutionsAsync(id);
        Assert.Single(executions, e => e.Stage == "retry");
        Assert.Single(executions, e => e.Stage == "handoff-correction");
        Assert.Single(executions, e => e.Task == replacement && e.Role == "implement" && e.Stage == "implement");
        Assert.DoesNotContain(executions, e => e.Task == replacement && e.Stage is "implement-repair" or "replan");
        Assert.Empty(await h.Store.ListReplansAsync(id));
        var feedback = await h.Store.ListFeedbackAsync(id);
        Assert.Single(feedback, f => f.Feedback.Reason == ReviewCheck.CorrectionRequested);
        Assert.Contains(feedback, f => f.Feedback.Reason == ReviewCheck.CorrectionExhausted && f.Feedback.ReviewExecutionId == source.ReviewId);
        var reviews = await h.Store.ListReviewsAsync(id);
        Assert.Equal(source.ReviewId, reviews[0].ExecutionId);
        if (success || outcome == "dispute-rejected")
        {
            var claims = Block(requests[1].Prompt, "task_repair_claims");
            Assert.Equal(source.ReviewId, claims.GetProperty("reviewExecutionId").GetInt64());
            Assert.Equal(source.Ids, Ids(claims.GetProperty("blockers")));
            var dispositions = claims.GetProperty("dispositions");
            Assert.Equal(source.Ids, Ids(dispositions));
            Assert.All(dispositions.EnumerateArray(), entry => Assert.Equal(success ? "addressed" : "disputed", entry.GetProperty("status").GetString()));
            Assert.True(Assert.Single(claims.GetProperty("factoryVerification").EnumerateArray()).GetProperty("passed").GetBoolean());
            Assert.Equal(success, Assert.Single(reviews, r => r.Task == replacement).Approved);
        }
        else Assert.Single(reviews);
        if (success)
        {
            Assert.Equal(["record.txt", "seed.txt"], Assert.Single(h.Workspaces.Commits).Paths);
            Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(id)).Completed);
            Assert.True(Assert.Single(reviews, r => r.Task is null).Approved);
        }
        else
        {
            Assert.Empty(h.Workspaces.Commits);
            Assert.Null((await h.Store.GetRunAsync(id))!.CommitSha);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(id));
            await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null, source.Request));
        }
    }

    [Fact]
    public async Task Only_explicit_clean_can_discard_the_handoff_candidate()
    {
        await using var h = new TaskRecoveryHarness();
        var source = await FailAndReopenAsync(h);
        var id = source.Run.Id;
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null));
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null, source.Request with { Mode = TaskRecoveryMode.Resume }));
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null,
            source.Request with { Mode = TaskRecoveryMode.Clean, ExplicitMode = false }));
        Assert.Equal("repaired\n", File.ReadAllText(source.Tracked));
        Assert.Equal("name and total\n", File.ReadAllText(source.Untracked));
        Assert.Single(await h.Store.ListTasksAsync(id));
        await h.Scheduler.RetryAsync(id, null, source.Request with { Mode = TaskRecoveryMode.Clean });
        Assert.Equal("base\n", File.ReadAllText(source.Tracked));
        Assert.False(File.Exists(source.Untracked));
        Assert.Equal(source.Calls, h.Runner.Calls.Count);
        Assert.Single(await h.Store.ListExecutionsAsync(id), e => e.Stage == "retry");
    }

    [Fact]
    public async Task Manual_final_command_repair_with_no_named_failed_tests_does_not_enroll()
    {
        await using var h = new TaskRecoveryHarness(autoFinalVerificationRetry: false);
        var repo = h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        h.Commands.On("check", FakeCommand.Pass(), FakeCommand.Fail(1, "compiler error"), FakeCommand.Pass());
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "investigate") return Task.FromResult(Answer(Investigation));
            if (call.Request.Role == "review") return Task.FromResult(Answer(Approval));
            File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, "seed.txt"), "implementation");
            return Task.FromResult(Answer("written"));
        };
        var failed = await h.FailAsync();
        Assert.False(Assert.Single(await h.Store.ListFinalVerificationsAsync(failed.Id)).Completed);
        await h.ReopenAsync();
        // Allocate through the manual pilot command-repair route. Restore ordinary
        // checks before running the allocated task; no impact map is needed.
        h.Config.Repos["r"] = repo with { TestImpact = new() { Replaces = ["test"], TestAssemblies = ["test.dll"] } };
        await h.Scheduler.RetryAsync(failed.Id, null);
        var task = Assert.Single(await h.Store.ListTasksAsync(failed.Id), t => t.State == TaskState.Pending);
        Assert.Null(task.Evidence);
        h.Config.Repos["r"] = repo;
        await h.ReopenAsync();
        var edits = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "review") return Task.FromResult(Answer(Rejection));
            if (call.Request.Tools != ToolProfile.WorktreeRead)
                File.WriteAllText(Path.Combine(call.Request.WorkingDirectory, "seed.txt"), $"repair {++edits}");
            return Task.FromResult(Answer("malformed"));
        };
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        await h.ReopenAsync();
        var feedback = await h.Store.ListFeedbackAsync(failed.Id, "implement", task.Number);
        Assert.Equal(ReviewCheck.CorrectionExhausted, feedback[^1].Feedback.Reason);
        Assert.Null(feedback[^1].Feedback.HandoffIdentity);
        var key = (await h.RequestAsync((await h.Store.GetRunAsync(failed.Id))!)).Source;
        Assert.Null(await h.Store.GetTaskCheckpointAsync(failed.Id, key.Plan, key.TaskNumber, key.ExecutionId));
        Assert.Equal("repair 2", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
    }

    [Fact]
    public async Task Handoff_mode_does_not_enroll_an_ordinary_provider_interruption()
    {
        await using var h = new TaskRecoveryHarness();
        var failed = await h.FailAsync();
        await h.ReopenAsync();
        var resume = await h.RequestAsync(failed);
        var calls = h.Runner.Calls.Count;
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, resume with { Mode = TaskRecoveryMode.Handoff }));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
        Assert.Equal(RunState.Queued, (await h.Scheduler.RetryAsync(failed.Id, null, resume))!.State);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
    }

    [Theory]
    [InlineData("untracked", false)]
    [InlineData("head", false)]
    [InlineData("unsafe", false)]
    [InlineData("source", false)]
    [InlineData("criteria", false)]
    [InlineData("criteria", true)]
    [InlineData("blockers", true)]
    [InlineData("specification", true)]
    [InlineData("selection", true)]
    [InlineData("tracked", true)]
    [InlineData("untracked", true)]
    [InlineData("head", true)]
    [InlineData("source", true)]
    public async Task Stale_inputs_never_dispatch_or_reset(string change, bool afterSelection)
    {
        await using var h = new TaskRecoveryHarness();
        var source = await FailAndReopenAsync(h);
        var id = source.Run.Id;
        if (afterSelection) await SelectAndReopenAsync(h, source);
        if (change == "tracked") File.WriteAllText(source.Tracked, "operator edit");
        if (change == "untracked") File.WriteAllText(source.Untracked, "operator edit");
        if (change == "head") h.Workspaces.Head = "advanced";
        if (change == "unsafe") h.Workspaces.Unsafe = true;
        if (change is "criteria" or "blockers" or "specification" or "selection")
        {
            await using var db = new SqliteConnection($"Data Source={h.Database}");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = change switch
            {
                "criteria" => "UPDATE tasks SET criteria='[]' WHERE state IN ('Replaced','Failed')",
                "blockers" => "UPDATE tasks SET assigned_blockers=NULL WHERE state='Pending'",
                "specification" => "DELETE FROM specifications",
                _ => "DELETE FROM handoff_recovery_selections"
            };
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        if (change == "source")
        {
            await using var conn = new SqliteConnection($"Data Source={h.Database}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            // Keep both IDs and the display feedback intact, but change an authoritative obligation.
            cmd.CommandText = "UPDATE reviews SET findings=replace(findings,'Missing name','Missing date') WHERE execution_id=$execution AND findings LIKE '%Missing name%'";
            cmd.Parameters.AddWithValue("$execution", source.ReviewId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        if (afterSelection)
        {
            h.Start();
            await h.Notifier.WaitForRunStateAsync(id, RunState.Failed);
        }
        else
        {
            await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null, source.Request));
            Assert.Single(await h.Store.ListTasksAsync(id));
            Assert.DoesNotContain(await h.Store.ListExecutionsAsync(id), e => e.Stage == "retry");
        }
        Assert.Equal(source.Calls, h.Runner.Calls.Count);
        Assert.Single(h.Commands.Requests);
        Assert.Empty(h.Workspaces.Commits);
        Assert.Equal(change == "tracked" ? "operator edit" : "repaired\n", File.ReadAllText(source.Tracked));
        Assert.Equal(change == "untracked" ? "operator edit" : "name and total\n", File.ReadAllText(source.Untracked));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enabling_investigation_after_selection_never_replans_or_cleans_the_retained_worktree(bool missingSelection)
    {
        await using var h = new TaskRecoveryHarness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Investigate = false };
        var source = await FailAndReopenAsync(h);
        await SelectAndReopenAsync(h, source);
        if (missingSelection)
        {
            await using var db = new SqliteConnection($"Data Source={h.Database}");
            await db.OpenAsync();
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM handoff_recovery_selections";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Investigate = true };
        h.Runner.Handler = (_, _, _) => Task.FromResult(Answer("malformed"));
        h.Start();
        await h.Notifier.WaitForRunStateAsync(source.Run.Id, RunState.Failed);
        if (missingSelection) Assert.Empty(h.Runner.Requests.Skip(source.Calls));
        else AssertReadOnly(Assert.Single(h.Runner.Requests.Skip(source.Calls)), source);
        Assert.Null(await h.Store.GetSpecificationAsync(source.Run.Id));
        Assert.Equal("name and total\n", File.ReadAllText(source.Untracked));
        Assert.Empty(h.Workspaces.Commits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Commit_start_cannot_substitute_different_bytes_even_without_mechanical_checks(bool verify)
    {
        await using var h = new TaskRecoveryHarness(verify: verify);
        var source = await FailAndReopenAsync(h);
        await SelectAndReopenAsync(h, source);
        h.Notifier.OnExecutionChanged = execution =>
        {
            if (execution is { State: ExecutionState.Running, Stage: "commit" })
                File.WriteAllText(source.Untracked, "operator change");
        };
        h.Runner.Handler = (call, _, _) => Task.FromResult(Answer(call.Request.Role == "implement" ? Claims(source.Ids) : Approval));
        h.Start();
        await h.Notifier.WaitForRunStateAsync(source.Run.Id, RunState.Failed);
        Assert.Equal(["implement", "review"], h.Runner.Requests.Skip(source.Calls).Select(r => r.Role));
        Assert.Equal("operator change", File.ReadAllText(source.Untracked));
        Assert.Empty(h.Workspaces.Commits);
    }

    [Fact]
    public async Task Resuming_a_limited_post_commit_panel_never_reinvestigates_a_completed_handoff()
    {
        await using var h = new TaskRecoveryHarness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Investigate = false };
        h.Config.Reviewers!.Add(new() { Name = "code-quality" });
        var source = await FailAndReopenAsync(h);
        var id = source.Run.Id;
        var replacement = await SelectAndReopenAsync(h, source);
        h.Config.Repos["r"] = h.Config.Repos["r"] with { Investigate = true };
        var panels = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            if (call.Request.Role == "implement") return Task.FromResult(Answer(Claims(source.Ids)));
            if (call.Request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal) && ++panels == 1)
                return Task.FromResult(new AgentResult(false, "limited", 0, 0,
                    UsageLimited: true, LimitResetsAt: DateTimeOffset.UtcNow.AddHours(1)));
            return Task.FromResult(Answer(Approval));
        };
        h.Start();
        await h.Notifier.WaitForRunStateAsync(id, RunState.Paused);
        await h.ReopenAsync();
        Assert.Equal(TaskState.Done, (await h.Store.ListTasksAsync(id)).Single(t => t.Number == replacement).State);
        Assert.Single(h.Workspaces.Commits);
        h.Start();
        await h.Scheduler.ResumeAsync(id);
        await h.Notifier.WaitForRunStateAsync(id, RunState.Succeeded);
        Assert.Equal(["implement", "review", "review", "review"], h.Runner.Requests.Skip(source.Calls).Select(r => r.Role));
        Assert.Equal(2, panels);
        Assert.Null(await h.Store.GetSpecificationAsync(id));
        Assert.Single(h.Workspaces.Commits);
    }

    [Fact]
    public async Task Resuming_a_usage_limit_after_reopen_cannot_replay_the_reserved_dispatch()
    {
        await using var h = new TaskRecoveryHarness();
        var source = await FailAndReopenAsync(h);
        await SelectAndReopenAsync(h, source);
        var id = source.Run.Id;
        h.Runner.Handler = (_, _, _) => Task.FromResult(new AgentResult(false, "limited", 0, 0,
            UsageLimited: true, LimitResetsAt: DateTimeOffset.UtcNow.AddHours(1)));
        h.Start();
        await h.Notifier.WaitForRunStateAsync(id, RunState.Paused);
        await h.ReopenAsync();
        h.Runner.Handler = (_, _, _) => Task.FromResult(Answer("unexpected second dispatch"));
        h.Start();
        await h.Scheduler.ResumeAsync(id);
        await h.Notifier.WaitForRunStateAsync(id, RunState.Failed);
        AssertReadOnly(Assert.Single(h.Runner.Requests.Skip(source.Calls)), source);
        Assert.Single(await h.Store.ListExecutionsAsync(id), e => e.Stage == "handoff-correction");
        Assert.Single(h.Commands.Requests);
        Assert.Empty(h.Workspaces.Commits);
        Assert.Equal("name and total\n", File.ReadAllText(source.Untracked));
    }

    [Fact]
    public async Task Interrupted_dispatch_cannot_be_reselected_after_reopening_the_database()
    {
        await using var h = new TaskRecoveryHarness();
        var source = await FailAndReopenAsync(h);
        var replacement = await SelectAndReopenAsync(h, source);
        h.Runner.Handler = null;
        h.Start();
        var dispatch = await h.Runner.WaitForCallAsync(source.Calls);
        AssertReadOnly(dispatch.Request, source);
        await h.ReopenAsync(); // Stop the scheduler while the runner is waiting for its answer.
        Assert.True(dispatch.SawCancellation);
        var id = source.Run.Id;
        await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(id, null, source.Request));
        h.Start();
        await h.ReopenAsync();
        Assert.Equal(source.Calls + 1, h.Runner.Calls.Count);
        var executions = await h.Store.ListExecutionsAsync(id);
        Assert.Single(executions, e => e.Stage == "retry");
        Assert.Single(executions, e => e.Task == replacement && e.Stage == "implement");
        Assert.Single(executions, e => e.Stage == "handoff-correction");
        Assert.Single(h.Commands.Requests);
        Assert.Empty(h.Workspaces.Commits);
        Assert.Equal("repaired\n", File.ReadAllText(source.Tracked));
        Assert.Equal("name and total\n", File.ReadAllText(source.Untracked));
    }
}
