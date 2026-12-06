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

        public Harness(bool providerFailure = false, bool immediate = false, int maxReplans = 0, bool verify = true, bool twoBlockers = false, string? routing = null)
        {
            _providerFailure = providerFailure;
            Directory.CreateDirectory(Repo);
            Git(Repo, "init", "--quiet", "-b", "main");
            Git(Repo, "config", "user.name", "test");
            Git(Repo, "config", "user.email", "test@example.invalid");
            Git(Repo, "config", "commit.gpgsign", "false");
            Git(Repo, "config", "core.autocrlf", "false");
            File.WriteAllText(Path.Combine(Repo, "seed.txt"), "base\n");
            File.WriteAllText(Path.Combine(Repo, ".gitignore"), "ignored.txt\n");
            Git(Repo, "add", "-A");
            Git(Repo, "commit", "--quiet", "-m", "base");
            Config = new FactoryConfig { ReviewRouting = routing, MaxAttempts = 2, MaxReplans = maxReplans, MaxVerifyRepairs = 0,
                Repos = new() { ["r"] = new RepoConfig { Path = Repo, BaseBranch = "main", Verify = verify ? [new() { Name = "verify", Command = "check" }] : [] } },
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
                        var findings = new List<object> {
                            new { severity = "must", criterion = "AC1", file = "seed.txt", line = 1, problem = _partialReviews == 1 ? "old blocker" : "remaining blocker", fix = "Prove the missing case" },
                            new { severity = "should", file = "seed.txt", line = 2, problem = "advice only", fix = "optional" } };
                        if (twoBlockers) findings.Add(new { severity = "must", criterion = "AC1", file = "seed.txt", line = 1,
                            problem = $"Missing edge case {_partialReviews}", fix = "Cover edge case" });
                        response = JsonSerializer.Serialize(new { summary = "rejected case", findings });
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

        public async Task<Run> FailAsync(RunState expected = RunState.Failed, string pbi = "PBI")
        {
            await Store.InitializeAsync();
            CreateScheduler();
            var run = await Scheduler.SubmitAsync("text", "recovery", pbi, "r");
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

    [Fact]
    public async Task Already_satisfied_first_task_uses_the_base_candidate_and_runs_the_final_gate()
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        File.WriteAllText(Path.Combine(h.Repo, "evidence.txt"), "already present\n");
        File.WriteAllText(Path.Combine(h.Repo, "existing.test"), "test behavior\n");
        Harness.Git(h.Repo, "add", "evidence.txt", "existing.test");
        Harness.Git(h.Repo, "commit", "--quiet", "-m", "existing behavior");
        var baseline = Harness.Git(h.Repo, "rev-parse", "HEAD");
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            var answer = request.Role == "investigate" ? """
                {"summary":"already done","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"Only","criteria":["AC1"]}]}
                """ : request.Role == "implement" ? """
                {"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"configured check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}
                """ : request.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal) ? """
                {"independentlyVerified":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"inspected","verification":"configured check passed","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}
                """ : request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal) ?
                """{"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"inspected"}],"findings":[]}""" : Pass;
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(RunState.Succeeded);
        var task = Assert.Single(await h.Store.ListTasksAsync(run.Id));
        Assert.Null(task.CommitSha);
        Assert.Equal(baseline, task.AlreadySatisfied!.Candidate);
        Assert.Equal(baseline, (await h.Store.GetRunAsync(run.Id))!.CommitSha);
        Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
        Assert.Equal("0", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task Already_satisfied_task_is_independently_reviewed_without_empty_commit(bool proactive, bool validReview, bool inconclusiveProbe)
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        var owner = proactive ? "First" : "unknown";
        var claim = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"the behavior exists","verification":"configured check","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""";
        var approved = """{"independentlyVerified":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"independent inspection","verification":"configured check passed","verificationFile":"existing.test","verificationLine":1,"command":"verify"}]}""";
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = JsonSerializer.Serialize(new
            {
                summary = "overlap",
                criteria = new[] { new { id = "AC1", text = "Behavior works", check = "test",
                    verification = new { risk = "boundary", existingEvidence = "unknown", gaps = "missing", level = "integration", ownership = owner } } },
                gaps = Array.Empty<object>(),
                tasks = new[] { new { title = "First", description = "Implement behavior", criteria = new[] { "AC1" } },
                    new { title = "Second", description = "Ensure behavior", criteria = new[] { "AC1" } } },
            });
            else if (request.Role == "implement")
            {
                var taskBlock = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (taskBlock.Contains("\"title\": \"First\""))
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior exists\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "existing.test"), "test behavior\n");
                }
                else answer = claim;
            }
            else if (request.Role == "review")
            {
                if (request.Prompt.StartsWith("Inspect the current committed repository", StringComparison.Ordinal)) answer = inconclusiveProbe ? "Not enough evidence." : claim;
                else if (request.Prompt.StartsWith("Independently assess whether", StringComparison.Ordinal))
                {
                    var source = Path.Combine(request.WorkingDirectory, "evidence.txt");
                    var test = Path.Combine(request.WorkingDirectory, "existing.test");
                    var observed = File.Exists(source) && File.ReadAllText(source) == "behavior exists\n" &&
                        File.Exists(test) && File.ReadAllText(test) == "test behavior\n";
                    answer = validReview && observed ? approved : "{\"independentlyVerified\":false}";
                }
                else if (request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                    answer = """{"summary":"ok","criteria":[{"id":"AC1","met":true,"reason":"reviewed"}],"findings":[]}""";
                else answer = Pass;
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(validReview ? RunState.Succeeded : RunState.Failed, "Implement and verify behavior.");
        var tasks = await h.Store.ListTasksAsync(run.Id);
        Assert.Equal(TaskState.Done, tasks[0].State);
        var second = tasks[1];
        if (validReview)
        {
            Assert.Equal(TaskState.Done, second.State);
            Assert.Null(second.CommitSha);
            Assert.NotNull(second.AlreadySatisfied);
            Assert.Equal("evidence.txt", Assert.Single(second.AlreadySatisfied!.IndependentEvidence).File);
            Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id));
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task is null && r.Approved);
            var commits = Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}");
            Assert.Equal("1", commits);
            var impls = (await h.Store.ListExecutionsAsync(run.Id)).Where(e => e.Stage == "implement" && e.Task == second.Number).ToArray();
            Assert.Equal(proactive && !inconclusiveProbe ? 0 : 1, impls.Length);
        }
        else
        {
            Assert.Equal(TaskState.Failed, second.State);
            Assert.Null(second.AlreadySatisfied);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        await h.ReopenAsync(start: false);
        var reread = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(second.AlreadySatisfied?.Candidate, reread.AlreadySatisfied?.Candidate);
        Assert.Equal(second.State, reread.State);
        if (!validReview)
        {
            Assert.NotNull(await h.Scheduler.RetryAsync(run.Id, null));
            h.Start();
            await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
            Assert.Null((await h.Store.ListTasksAsync(run.Id))[1].AlreadySatisfied);
            Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "already-satisfied-review"));
            Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clean_claim_with_tool_or_provider_failure_never_completes_the_task(bool providerFailure)
    {
        await using var h = new Harness();
        h.Runner.Handler = async (call, _, _) =>
        {
            var request = call.Request;
            if (request.Role == "investigate") return new AgentResult(true, null, 1, 1, """
                {"summary":"overlap","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"First","criteria":["AC1"]},{"title":"Second","criteria":["AC1"]}]}
                """);
            if (request.Role == "implement")
            {
                var task = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (task.Contains("\"title\": \"First\""))
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior\n");
                    return new AgentResult(true, null, 1, 1, "done");
                }
                if (!providerFailure) await call.OnOutput(new AgentOutput("error", "Tool error: read failed"));
                return new AgentResult(!providerFailure, providerFailure ? "provider interrupted" : null, 1, 1,
                    """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}""");
            }
            return new AgentResult(true, null, 1, 1, Pass);
        };
        var run = await h.FailAsync(RunState.Failed);
        var second = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, second.State);
        Assert.Null(second.AlreadySatisfied);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
    }

    [Fact]
    public async Task A_no_change_claim_cannot_dismiss_an_open_task_review_blocker()
    {
        await using var h = new Harness();
        var secondImplementations = 0;
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = """
                {"summary":"overlap","criteria":[{"id":"AC1","text":"Behavior","check":"test"}],"gaps":[],
                "tasks":[{"title":"First","criteria":["AC1"]},{"title":"Second","criteria":["AC1"]}]}
                """;
            else if (request.Role == "implement")
            {
                var task = request.Prompt.Split("<task>")[1].Split("</task>")[0];
                if (task.Contains("\"title\": \"First\"")) File.WriteAllText(Path.Combine(request.WorkingDirectory, "evidence.txt"), "behavior\n");
                else if (++secondImplementations == 1) File.WriteAllText(Path.Combine(request.WorkingDirectory, "unfinished.txt"), "unfinished\n");
                else answer = """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}""";
            }
            else if (request.Role == "review")
                answer = secondImplementations == 0 ? Pass : """{"summary":"unresolved","findings":[{"severity":"must","criterion":"AC1","file":"unfinished.txt","line":1,"problem":"Required behavior is incomplete"}]}""";
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(RunState.Failed);
        var task = (await h.Store.ListTasksAsync(run.Id))[1];
        Assert.Equal(TaskState.Failed, task.State);
        Assert.Null(task.AlreadySatisfied);
        Assert.Equal(2, secondImplementations);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.Equal("1", Harness.Git(h.Repo, "rev-list", "--count", $"main..cfactory/run-{run.Id}"));
        await h.ReopenAsync(start: false);
        h.Runner.Handler = (_, _, _) => Task.FromResult(new AgentResult(true, null, 1, 1,
            """{"alreadySatisfied":true,"evidence":[{"criterion":"AC1","file":"evidence.txt","line":1,"observation":"exists","verification":"check"}]}"""));
        await h.Scheduler.RetryAsync(run.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(run.Id, RunState.Failed);
        Assert.DoesNotContain(await h.Store.ListExecutionsAsync(run.Id), e => e.Stage == "already-satisfied-review");
        Assert.DoesNotContain(await h.Store.ListTasksAsync(run.Id), t => t.AlreadySatisfied is not null);
        Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task.Number && !r.Approved);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Verification_plan_follows_real_workspace_through_review_and_restart(bool writeRequiredTests)
    {
        await using var h = new Harness();
        h.Config.Repos["r"] = h.Config.Repos["r"] with { FinalVerification = true };
        File.WriteAllText(Path.Combine(h.Repo, "integration.test"), "existing integration verification\n");
        Harness.Git(h.Repo, "add", "integration.test");
        Harness.Git(h.Repo, "commit", "--quiet", "-m", "existing integration test");
        h.Runner.Handler = (call, _, _) =>
        {
            var request = call.Request;
            string? answer = null;
            if (request.Role == "investigate") answer = """
                {"summary":"verification","criteria":[
                  {"id":"AC1","text":"Existing integration remains","check":"test","verification":{"risk":"existing path","existingEvidence":"integration.test","gaps":"none","level":"integration","ownership":"none"}},
                  {"id":"AC2","text":"Failure is covered","check":"test","verification":{"risk":"failure path","existingEvidence":"unknown","gaps":"missing failure case","level":"integration","ownership":"Deliver"}},
                  {"id":"AC3","text":"Required unit test exists","check":"test","verification":{"risk":"boundary","existingEvidence":"unknown","gaps":"PBI requires unit test","level":"unit","ownership":"Deliver"}}
                ],"gaps":[],"tasks":[{"title":"Deliver","description":"Deliver behavior and required tests","criteria":["AC1","AC2","AC3"]}]}
                """;
            else if (request.Role == "implement")
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "behavior.txt"), "implemented\n");
                if (writeRequiredTests)
                {
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "failure.test"), "failure case\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "required-unit.test"), "boundary case\n");
                }
            }
            else if (request.Role == "review")
            {
                var integration = File.Exists(Path.Combine(request.WorkingDirectory, "integration.test"));
                var failure = File.Exists(Path.Combine(request.WorkingDirectory, "failure.test"));
                var required = File.Exists(Path.Combine(request.WorkingDirectory, "required-unit.test"));
                if (request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                    answer = JsonSerializer.Serialize(new { summary = "final", criteria = new[] {
                        new { id = "AC1", met = integration, reason = "integration.test" },
                        new { id = "AC2", met = failure, reason = "failure.test" },
                        new { id = "AC3", met = required, reason = "required-unit.test" } }, findings = Array.Empty<object>() });
                else
                    answer = JsonSerializer.Serialize(new { summary = "workspace inspection", findings =
                        new[] { (integration, "AC1"), (failure, "AC2"), (required, "AC3") }
                            .Where(x => !x.Item1).Select(x => new { severity = "must", criterion = x.Item2, problem = "Required verification file is missing" }).ToArray() });
            }
            return Task.FromResult(new AgentResult(true, null, 1, 1, answer));
        };
        var run = await h.FailAsync(writeRequiredTests ? RunState.Succeeded : RunState.Failed,
            "Keep the existing integration behavior, cover failure, and add an explicit unit test.");
        var reviews = await h.Store.ListReviewsAsync(run.Id);
        var criterion = (await h.Store.GetSpecificationAsync(run.Id))!.Criteria;
        Assert.Equal("integration.test", criterion[0].Verification!.ExistingEvidence);
        Assert.Equal("missing failure case", criterion[1].Verification!.Gaps);
        Assert.Equal("unit", criterion[2].Verification!.Level);
        if (writeRequiredTests)
        {
            Assert.All(reviews, r => Assert.True(r.Approved));
            Assert.Contains(reviews, r => r.Task is null);
            Assert.True(Assert.Single(await h.Store.ListFinalVerificationsAsync(run.Id)).Completed);
            Assert.Single(await h.Store.ListTasksAsync(run.Id));
            var changed = Harness.Git(h.Repo, "show", "--format=", "--name-only", $"cfactory/run-{run.Id}");
            Assert.Contains("required-unit.test", changed);
            Assert.DoesNotContain("integration.test", changed);
        }
        else
        {
            Assert.Contains(reviews, r => !r.Approved && r.Findings.Any(f => f.Criterion == "AC2" && f.Severity == RuleSeverity.Must));
            Assert.DoesNotContain(reviews, r => r.Task is null);
            Assert.Empty(await h.Store.ListFinalVerificationsAsync(run.Id));
        }
        await h.ReopenAsync(start: false);
        var persisted = (await h.Store.GetSpecificationAsync(run.Id))!.Criteria;
        Assert.Equal(criterion[0].Verification, persisted[0].Verification);
        Assert.Equal(criterion[2].Verification, persisted[2].Verification);
    }

    [Theory]
    [InlineData("green", "replace", true)]
    [InlineData("final-failure", "replace", true)]
    [InlineData("last-check-failure", "replace", true)]
    [InlineData("no-checks", "replace", true)]
    [InlineData("green", "unsolvable", true)]
    [InlineData("green", "empty", true)]
    [InlineData("green", "empty", false)]
    [InlineData("green", "tampered", true)]
    [InlineData("green", "unchanged", true)]
    public async Task Automatic_replan_retains_only_verified_work_and_cleans_up_without_replacements(
        string verification, string outcome, bool acceptedTask)
    {
        await using var h = new Harness(maxReplans: 1, verify: verification != "no-checks", twoBlockers: true);
        if (verification != "no-checks")
            h.Config.Repos["r"].Verify.Add(new() { Name = "second-check", Command = "check-more" });
        if (verification is "final-failure" or "last-check-failure")
            h.Commands.On(verification == "final-failure" ? "check" : "check-more",
                FakeCommand.Pass(), FakeCommand.Pass(), FakeCommand.Fail(1), FakeCommand.Pass());
        var original = h.Runner.Handler!;
        string? replanPrompt = null;
        string? head = null;
        var replacementPrompts = new List<string>();
        var replacing = false;
        var checksAtDispatch = 0;
        var decisions = 0;
        h.Runner.Handler = async (call, index, ct) =>
        {
            var request = call.Request;
            if (request.Role == "investigate" && request.Prompt.Contains("\"solvable\"", StringComparison.Ordinal))
            {
                replanPrompt = request.Prompt;
                head = Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD");
                Assert.Equal("partial 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                Assert.Equal(acceptedTask, File.Exists(Path.Combine(request.WorkingDirectory, "accepted.txt")));
                replacing = true;
                if (outcome == "tampered") File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), "not what was verified");
                var review = (await h.Store.ListReviewsAsync(1)).Last(r => !r.Approved);
                var ids = new[] { $"R{review.ExecutionId}-B1", $"R{review.ExecutionId}-B2" };
                var split = verification is "green" or "no-checks";
                // The first proposal silently drops the second current blocker. Correction must name it.
                decisions++;
                if (verification == "green" && outcome == "replace" && decisions == 1)
                    return new AgentResult(true, null, 1, 1, JsonSerializer.Serialize(new { solvable = true, planChange = "ownership",
                        reason = "Assign one fix", tasks = new[] { new { title = "Only one", criteria = new[] { "AC1" }, blockerIds = ids[..1] } } }));
                var json = outcome switch
                {
                    "unchanged" => JsonSerializer.Serialize(new { solvable = true, planChange = "scope", reason = "Retry.",
                        tasks = new[] { new { title = "Renamed", criteria = new[] { "AC1" }, blockerIds = ids },
                            new { title = "Renamed again", criteria = new[] { "AC1" }, blockerIds = Array.Empty<string>() } } }),
                    "unsolvable" => """{"solvable":false,"reason":"Which deployment is authoritative?"}""",
                    "empty" => """{"solvable":true,"reason":"committed code meets AC1","tasks":[],"met":["AC1"]}""",
                    _ => JsonSerializer.Serialize(new { solvable = true, planChange = "ownership", reason = "Separate implementation and edge-case evidence.",
                        tasks = new[] { new { title = "Replacement", criteria = new[] { "AC1" }, blockerIds = split ? ids[..1] : ids },
                            new { title = "Later", criteria = split ? new[] { "AC1" } : Array.Empty<string>(), blockerIds = split ? ids[1..] : Array.Empty<string>() } } })
                };
                return new AgentResult(true, null, 1, 1, json);
            }
            if (replacing && request.Role == "implement")
            {
                replacementPrompts.Add(request.Prompt);
                if (replacementPrompts.Count == 1)
                {
                    var retained = verification == "green";
                    Assert.Equal(retained ? "partial 2\n" : "base\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "seed.txt")));
                    Assert.Equal(retained, File.Exists(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    if (retained) Assert.Equal("untracked 2\n", File.ReadAllText(Path.Combine(request.WorkingDirectory, "partial.txt")));
                    Assert.Equal(head, Harness.Git(request.WorkingDirectory, "rev-parse", "HEAD"));
                    checksAtDispatch = h.Commands.Requests.Count;
                }
                File.WriteAllText(Path.Combine(request.WorkingDirectory, $"replacement-{replacementPrompts.Count}.txt"), "done\n");
                return new AgentResult(true, null, 1, 1, "done");
            }
            if (replacing && request.Role == "review")
                return new AgentResult(true, null, 1, 1, request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal)
                    ? """{"summary":"accepted","criteria":[{"id":"AC1","met":true,"reason":"proof"}],"findings":[]}""" : Pass);
            if (!acceptedTask && request.Role == "investigate")
                return new AgentResult(true, null, 1, 1,
                    """{"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],"tasks":[{"title":"Partial","criteria":["AC1"]}]}""");
            return await original(call, index, ct);
        };

        var expected = outcome == "replace" ? RunState.Succeeded : RunState.Failed;
        var run = await h.FailAsync(expected);
        Assert.NotNull(replanPrompt);
        if (acceptedTask)
            Assert.Equal((await h.Store.ListTasksAsync(run.Id)).First(t => t.Number == 1).CommitSha, head);
        if (outcome == "tampered")
        {
            Assert.Contains("checkpoint is stale", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Empty(replacementPrompts);
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            return;
        }
        if (outcome is "empty" or "unchanged")
        {
            if (outcome == "unchanged") Assert.Contains("unchanged obligations and owners", replanPrompt);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Equal(2, (await h.Store.ListExecutionsAsync(run.Id)).Count(e => e.Stage == "replan"));
            Assert.Empty(await h.Store.ListReplansAsync(run.Id));
            Assert.Empty(replacementPrompts);
            Assert.True(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            return;
        }
        if (outcome == "unsolvable")
        {
            Assert.Contains("Which deployment is authoritative?", run.FailureReason);
            Assert.Contains("Open blockers:", run.FailureReason);
            Assert.Empty(Harness.Git(run.WorktreePath!, "status", "--porcelain", "--untracked-files=all"));
            Assert.Equal(head, Harness.Git(run.WorktreePath!, "rev-parse", "HEAD"));
            Assert.Equal("base\n", File.ReadAllText(Path.Combine(run.WorktreePath!, "seed.txt")));
            Assert.False(File.Exists(Path.Combine(run.WorktreePath!, "partial.txt")));
            return;
        }
        Assert.Equal(2, replacementPrompts.Count);
        Assert.DoesNotContain("<replan_handoff>", replacementPrompts[1]);
        if (verification != "no-checks") Assert.True(h.Commands.Requests.Count >= checksAtDispatch + 4);
        var reviews = (await h.Store.ListReviewsAsync(run.Id)).Where(r => r.Task == 2 && r.Reviewer is null).OrderBy(r => r.ExecutionId).ToList();
        foreach (var task in new[] { 4, 5 })
            Assert.Contains(await h.Store.ListReviewsAsync(run.Id), r => r.Task == task && r.Reviewer is null);
        if (verification == "green")
        {
            Assert.Equal(2, reviews.Count);
            foreach (var prompt in new[] { replanPrompt!, replacementPrompts[0] })
            {
                Assert.Contains("uncommitted work", prompt);
                Assert.Contains("seed.txt", prompt);
                Assert.Contains("partial.txt", prompt);
                Assert.Contains($"R{reviews[^1].ExecutionId}-B1", prompt);
                Assert.DoesNotContain("changes were discarded", prompt);
                Assert.DoesNotContain("will not survive that reset", prompt);
            }
            var evidence = replanPrompt!.Split("<recovery_evidence>")[1].Split("</recovery_evidence>")[0];
            Assert.DoesNotContain($"R{reviews[0].ExecutionId}-B1", evidence);
            Assert.DoesNotContain("advice only", evidence);
            for (var i = 0; i < 2; i++)
            {
                var own = $"R{reviews[^1].ExecutionId}-B{i + 1}";
                Assert.Contains(own, replacementPrompts[i]);
                Assert.DoesNotContain($"R{reviews[^1].ExecutionId}-B{2 - i}", replacementPrompts[i]);
                Assert.Equal(own, Assert.Single((await h.Store.ListTasksAsync(run.Id))[3 + i].AssignedBlockers!).Id);
            }
            Assert.Equal(2, decisions);
            Assert.Contains($"unassigned blockers: R{reviews[^1].ExecutionId}-B2", replanPrompt);
            Assert.Contains("If you return replacement tasks", replanPrompt);
            Assert.Contains("Plan only the remaining work", replanPrompt);
        }
        else Assert.DoesNotContain("<replan_handoff>", replacementPrompts[0]);
    }

    [Theory]
    [InlineData("all")]
    [InlineData("changed-files")]
    public async Task Unreadable_decision_consumes_one_lifetime_slot_across_reopen_and_operator_retry(string routing)
    {
        await using var h = new Harness(maxReplans: 1, routing: routing);
        // The script returns investigation JSON (no solvable decision) on both replan dispatches.
        var failed = await h.FailAsync();
        var attempts = (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").ToArray();
        Assert.Equal(new[] { 1, 2 }, attempts.Select(e => e.Attempt));
        Assert.Empty(await h.Store.ListReplansAsync(failed.Id));
        await h.ReopenAsync(start: false);
        h.Recovering = false;
        await h.Scheduler.RetryAsync(failed.Id, null);
        h.Start();
        await h.Notifier.WaitForRunStateAsync(failed.Id, RunState.Failed);
        var reason = (await h.Store.GetRunAsync(failed.Id))!.FailureReason;
        Assert.Contains("Lifetime replan budget exhausted (1/1)", reason);
        Assert.Contains("Open blockers:", reason);
        Assert.Equal(attempts.Select(e => e.Id),
            (await h.Store.ListExecutionsAsync(failed.Id)).Where(e => e.Stage == "replan").Select(e => e.Id));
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
