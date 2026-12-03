using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

public sealed class TaskRecoveryTests
{
    private const string Pass = """{"summary":"fresh review passed","findings":[]}""";
    private const string Investigation = """
        {"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],
        "tasks":[{"title":"Accepted","description":"first","criteria":["AC1"]},
        {"title":"Partial","description":"second","criteria":["AC1"]},
        {"title":"Following","description":"third","criteria":["AC1"]}]}
        """;

    private sealed class Harness : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-recovery-" + Guid.NewGuid().ToString("N"));
        public string Repo => Path.Combine(Root, "repo");
        private string Database => Path.Combine(Root, "factory.db");
        public SqliteRunStore Store { get; private set; }
        public IWorkspaceProvider Workspaces { get; set; } = new GitWorkspaceProvider();
        public CFactory.Core.Tests.FakeAgentRunner Runner { get; } = new() { AnswersInvestigation = false };
        public FakeCommandRunner Commands { get; } = new();
        public RecordingNotifier Notifier { get; private set; } = new() { WaitTimeout = TimeSpan.FromSeconds(90) };
        public FactoryConfig Config { get; }
        public RunScheduler Scheduler { get; private set; } = null!;
        private CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        public bool Recovering { get; set; }
        public string? GateFailure { get; set; }
        public Func<AgentRequest, Task>? OnContinuation { get; set; }
        public List<string> FollowingPrompts { get; } = [];
        private int _partialCalls;
        private int _partialReviews;
        private string _title = "";
        private readonly bool _providerFailure;

        public Harness(bool providerFailure = false, bool immediate = false)
        {
            _providerFailure = providerFailure;
            Directory.CreateDirectory(Repo);
            Git(Repo, "init", "--quiet", "-b", "main");
            Git(Repo, "config", "user.name", "test");
            Git(Repo, "config", "user.email", "test@example.invalid");
            Git(Repo, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(Repo, "seed.txt"), "base\n");
            File.WriteAllText(Path.Combine(Repo, ".gitignore"), "ignored.txt\n");
            Git(Repo, "add", "-A");
            Git(Repo, "commit", "--quiet", "-m", "base");
            Config = new FactoryConfig { MaxAttempts = 2, MaxReplans = 0, MaxVerifyRepairs = 0,
                Repos = new() { ["r"] = new RepoConfig { Path = Repo, BaseBranch = "main", Verify = [new() { Name = "verify", Command = "check" }] } },
                Reviewers = [new() { Name = "acceptance" }] };
            Store = new(Database, TimeProvider.System);
            Runner.Handler = async (call, _, _) =>
            {
                var request = call.Request;
                string? response = null;
                var success = true;
                if (request.Role == "investigate") response = Investigation;
                else if (request.Role == "implement")
                {
                    var start = request.Prompt.IndexOf("<task>", StringComparison.Ordinal) + "<task>".Length;
                    var end = request.Prompt.IndexOf("</task>", StringComparison.Ordinal);
                    using var task = JsonDocument.Parse(request.Prompt[start..end]);
                    _title = task.RootElement.GetProperty("title").GetString()!;
                    if (_title == "Accepted") File.WriteAllText(Path.Combine(request.WorkingDirectory, "accepted.txt"), "accepted\n");
                    else if (_title == "Following")
                    {
                        FollowingPrompts.Add(request.Prompt);
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "following.txt"), "next\n");
                    }
                    else
                    {
                        if (Recovering && OnContinuation is not null) await OnContinuation(request);
                        _partialCalls++;
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), $"partial {_partialCalls}\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "partial.txt"), $"untracked {_partialCalls}\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "ignored.txt"), "cache\n");
                        success = Recovering || !_providerFailure || _partialCalls < (immediate ? 1 : 2);
                    }
                    response = "implementation edited files";
                    if (request.Prompt.Contains("<task_review_checklist>"))
                    {
                        using var checklist = JsonDocument.Parse(request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
                        response = JsonSerializer.Serialize(new { dispositions = checklist.RootElement.EnumerateArray().Select(e => new
                        { id = e.GetProperty("id").GetString(), status = "addressed", change = "Synthetic repair", reference = "RecoveryTest asserts partial bytes" }).ToArray() });
                    }
                }
                else if (request.Role == "review")
                {
                    if (request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                        response = """{"summary":"final accepted","criteria":[{"id":"AC1","met":true,"reason":"fresh proof"}],"findings":[]}""";
                    else if (_title == "Partial" && (!Recovering || GateFailure == "review"))
                    {
                        _partialReviews++;
                        response = JsonSerializer.Serialize(new { summary = "rejected case", findings = new object[] {
                            new { severity = "must", criterion = "AC1", file = "seed.txt", line = 1, problem = _partialReviews == 1 ? "old blocker" : "remaining blocker", fix = "Prove the missing case" },
                            new { severity = "should", file = "seed.txt", line = 2, problem = "advice only", fix = "optional" } } });
                    }
                    else response = Pass;
                }
                return new AgentResult(success, success ? null : "provider connection interrupted", 1, 1, response);
            };
        }

        private void CreateScheduler()
        {
            var pipelines = new PipelineSelector(Store, Workspaces, Config, Path.Combine(Root, "trees"), Commands,
                new RulesLocation(Path.Combine(Root, "rules"), false));
            Scheduler = new(Store, Runner, pipelines, Workspaces, Config, Notifier, Root, passRetryDelay: TimeSpan.Zero);
        }

        public async Task<Run> FailAsync(RunState expected = RunState.Failed)
        {
            await Store.InitializeAsync();
            CreateScheduler();
            var run = await Scheduler.SubmitAsync("text", "recovery", "PBI", "r");
            _loop = Scheduler.RunLoopAsync(_stop.Token);
            await Notifier.WaitForRunStateAsync(run.Id, expected);
            return (await Store.GetRunAsync(run.Id))!;
        }

        public async Task ReopenAsync(bool start = true)
        {
            _stop.Cancel();
            await _loop;
            _stop.Dispose();
            _stop = new();
            await Store.DisposeAsync();
            Store = new(Database, TimeProvider.System);
            await Store.InitializeAsync();
            Workspaces = new GitWorkspaceProvider();
            Notifier = new() { WaitTimeout = TimeSpan.FromSeconds(90) };
            CreateScheduler();
            Recovering = true;
            if (start) _loop = Scheduler.RunLoopAsync(_stop.Token);
        }

        public void Start() => _loop = Scheduler.RunLoopAsync(_stop.Token);
        public void UseWorkspaces(IWorkspaceProvider provider) { Workspaces = provider; CreateScheduler(); }

        public async Task<TaskRecoveryRequest> RequestAsync(Run run, TaskRecoveryMode mode = TaskRecoveryMode.Resume)
        {
            var source = await TaskRecoveryPlan.SourceAsync(Store, run);
            Assert.True(source is not null, run.FailureReason);
            return new(mode, source);
        }

        public static string Git(string directory, params string[] args)
        {
            var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(directory);
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            using var process = Process.Start(psi)!;
            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.True(process.ExitCode == 0, error);
            return output.Trim();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            await _loop;
            _stop.Dispose();
            await Store.DisposeAsync();
            SqliteConnection.ClearAllPools();
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Resume_after_restart_preserves_bytes_and_accepted_work_and_delivers_source_feedback(bool providerFailure, bool immediate)
    {
        await using var h = new Harness(providerFailure, immediate);
        var failed = await h.FailAsync();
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
    [InlineData("source")]
    [InlineData("bytes")]
    [InlineData("head")]
    [InlineData("registration")]
    [InlineData("gitfile")]
    [InlineData("checkpoint")]
    public async Task Unsafe_or_stale_resume_refuses_without_reset_or_dispatch(string change)
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        var path = failed.WorktreePath!;
        if (change == "source") request = request with { Source = request.Source with { ExecutionId = request.Source.ExecutionId + 1 } };
        if (change == "bytes") File.AppendAllText(Path.Combine(path, "seed.txt"), "changed");
        if (change == "head") Harness.Git(path, "commit", "--allow-empty", "--quiet", "-m", "advanced");
        if (change == "gitfile")
        {
            File.SetAttributes(Path.Combine(path, ".git"), FileAttributes.Normal);
            File.WriteAllText(Path.Combine(path, ".git"), "gitdir: invalid");
        }
        if (change == "registration") Harness.Git(h.Repo, "worktree", "unlock", path);
        if (change == "registration") Harness.Git(h.Repo, "worktree", "remove", "--force", path);
        if (change == "checkpoint")
        {
            await using var conn = new SqliteConnection($"Data Source={Path.Combine(h.Root, "factory.db")}");
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM task_checkpoints";
            await cmd.ExecuteNonQueryAsync();
        }
        var calls = h.Runner.Calls.Count;
        var bytes = Directory.Exists(path) ? File.ReadAllBytes(Path.Combine(path, "seed.txt")) : null;
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains(change switch
        {
            "source" or "bytes" or "head" => "stale",
            "checkpoint" => "no recorded checkpoint",
            "gitfile" => ".git",
            _ => "worktree",
        }, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        if (bytes is not null) Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(path, "seed.txt")));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Theory]
    [InlineData("unsafe")]
    [InlineData("advanced-head")]
    [InlineData("no-edits")]
    [InlineData("usage-limit")]
    public async Task Unsafe_or_ineligible_failure_never_offers_a_checkpoint_or_hides_diagnostic(string failure)
    {
        await using var h = new Harness(true);
        var handler = h.Runner.Handler!;
        h.Runner.Handler = async (call, output, ct) =>
        {
            var result = await handler(call, output, ct);
            if (result.Success) return result;
            var path = call.Request.WorkingDirectory;
            if (failure == "unsafe")
            {
                File.SetAttributes(Path.Combine(path, ".git"), FileAttributes.Normal);
                File.WriteAllText(Path.Combine(path, ".git"), "gitdir: tampered");
            }
            if (failure == "advanced-head") Harness.Git(path, "commit", "--allow-empty", "--quiet", "-m", "unexpected");
            if (failure == "no-edits")
            {
                Harness.Git(path, "checkout", "--", "seed.txt");
                File.Delete(Path.Combine(path, "partial.txt"));
            }
            return failure == "usage-limit" ? result with { UsageLimited = true, LimitResetsAt = DateTimeOffset.UtcNow.AddHours(1) } : result;
        };
        var run = await h.FailAsync(failure == "usage-limit" ? RunState.Paused : RunState.Failed);
        var execution = (await h.Store.ListExecutionsAsync(run.Id)).Last(e => e.Stage == "implement");
        Assert.Null(await h.Store.GetTaskCheckpointAsync(run.Id, 1, execution.Task!.Value, execution.Id));
        if (failure != "usage-limit") Assert.Contains("provider connection interrupted", run.FailureReason!);
        else Assert.Equal(ExecutionState.Limited, execution.State);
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

    [Fact]
    public async Task Unsupported_provider_refuses_resume_without_a_clean_fallback()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        var provider = new FakeWorkspaceProvider();
        h.UseWorkspaces(provider);
        var ex = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("does not support validated checkpoints", ex.Message);
        Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
        Assert.DoesNotContain("reset", provider.Calls);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
    }

    [Fact]
    public async Task Failed_clean_reset_releases_the_claim_without_publishing_replacements()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed, TaskRecoveryMode.Clean);
        await h.ReopenAsync(start: false);
        var provider = new FakeWorkspaceProvider();
        provider.Throws["reset"] = new WorkspaceException("reset unavailable");
        h.UseWorkspaces(provider);
        var error = await Assert.ThrowsAsync<ProceedRefusedException>(() => h.Scheduler.RetryAsync(failed.Id, null, request));
        Assert.Contains("reset unavailable", error.Message);
        Assert.Equal(3, (await h.Store.ListTasksAsync(failed.Id)).Count);
        Assert.Equal(RunState.Failed, (await h.Store.GetRunAsync(failed.Id))!.State);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "retry");
        var source = request.Source;
        Assert.NotNull(await h.Store.TryClaimTaskRecoveryAsync(failed.Id, source.Plan, source.TaskNumber, source.ExecutionId));
    }

    [Fact]
    public async Task Dispatch_revalidates_queued_checkpoint_before_calling_agent()
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        await h.ReopenAsync(start: false);
        await h.Scheduler.RetryAsync(failed.Id, null, request);
        File.AppendAllText(Path.Combine(failed.WorktreePath!, "seed.txt"), "after queue");
        var calls = h.Runner.Calls.Count;
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Equal(calls, h.Runner.Calls.Count);
        Assert.Contains("changed", (await h.Store.GetRunAsync(failed.Id))!.FailureReason!, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("after queue", File.ReadAllText(Path.Combine(failed.WorktreePath!, "seed.txt")));
    }

    [Theory]
    [InlineData("verify")]
    [InlineData("review")]
    public async Task Continuation_must_pass_fresh_verification_and_review_before_commit(string gate)
    {
        await using var h = new Harness(true);
        var failed = await h.FailAsync();
        var request = await h.RequestAsync(failed);
        var head = Harness.Git(failed.WorktreePath!, "rev-parse", "HEAD");
        await h.ReopenAsync();
        h.GateFailure = gate;
        if (gate == "verify") h.Commands.On("check", FakeCommand.Fail(1, "fresh verify failure"));
        await h.Scheduler.RetryAsync(failed.Id, null, request);
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        Assert.Equal(head, Harness.Git(failed.WorktreePath!, "rev-parse", "HEAD"));
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(failed.Id), e => e.Stage == "commit" && e.Task != 1);
        Assert.Empty(h.FollowingPrompts);
    }
}
