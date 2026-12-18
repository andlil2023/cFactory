using System.Diagnostics;
using System.Text.Json;
using CFactory.Contracts;
using CFactory.Core;
using CFactory.Core.Tests;
using CFactory.Storage;
using CFactory.Workspaces;
using Microsoft.Data.Sqlite;

namespace CFactory.Host.Tests;

// Shared harness for the task recovery tests. The tests are split across several classes so xUnit can run them in parallel;
// each case drives the real scheduler against a real Git repository and is expensive on its own.
public abstract class TaskRecoveryTestBase
{
    protected const string Pass = """{"summary":"fresh review passed","findings":[]}""";
    protected const string Investigation = """
        {"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],
        "tasks":[{"title":"Accepted","description":"first","criteria":["AC1"]},
        {"title":"Partial","description":"second","criteria":["AC1"]},
        {"title":"Following","description":"third","criteria":["AC1"]}]}
        """;

    protected sealed class Harness : IAsyncDisposable
    {
        // A run that settles in the wrong state fails the wait at once (RecordingNotifier), so this limit only bounds a run
        // still in progress. Each scenario starts many git processes; on a loaded machine, such as a factory verifying
        // two runs at once, a healthy scenario can exceed 90 seconds.
        private static readonly TimeSpan RunWaitTimeout = TimeSpan.FromMinutes(5);

        public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-recovery-" + Guid.NewGuid().ToString("N"));
        public string Repo => Path.Combine(Root, "repo");
        private string Database => Path.Combine(Root, "factory.db");
        public SqliteRunStore Store { get; private set; }
        public IWorkspaceProvider Workspaces { get; set; } = new GitWorkspaceProvider();
        public CFactory.Core.Tests.FakeAgentRunner Runner { get; } = new() { AnswersInvestigation = false };
        public FakeCommandRunner Commands { get; } = new();
        public RecordingNotifier Notifier { get; private set; } = new() { WaitTimeout = RunWaitTimeout };
        public FactoryConfig Config { get; }
        public RunScheduler Scheduler { get; private set; } = null!;
        private CancellationTokenSource _stop = new();
        private Task _loop = Task.CompletedTask;
        public bool Recovering { get; set; }
        public bool ReportPlanConflict { get; init; }
        public string? GateFailure { get; set; }
        public Func<AgentRequest, Task>? OnContinuation { get; set; }
        public List<string> FollowingPrompts { get; } = [];
        private int _partialCalls;
        private int _partialReviews;
        private string _title = "";
        private readonly bool _providerFailure;

        public Harness(bool providerFailure = false, bool immediate = false, int maxReplans = 0, bool verify = true, bool twoBlockers = false, int maxAttempts = 2,
            int maxNewTasksPerReplan = 3, int maxReplacedTasksPerRun = 10)
        {
            _providerFailure = providerFailure;
            Directory.CreateDirectory(Repo);
            Git(Repo, "init", "--quiet", "-b", "main");
            // One append instead of a git process per setting. Automatic maintenance is off so commits
            // do not start a background `git maintenance run --auto` process.
            File.AppendAllText(Path.Combine(Repo, ".git", "config"), """
                [user]
                	name = test
                	email = test@example.invalid
                [commit]
                	gpgsign = false
                [core]
                	autocrlf = false
                [maintenance]
                	auto = false
                [gc]
                	auto = 0

                """);
            File.WriteAllText(Path.Combine(Repo, "seed.txt"), "base\n");
            File.WriteAllText(Path.Combine(Repo, ".gitignore"), "ignored.txt\n");
            Git(Repo, "add", "-A");
            Git(Repo, "commit", "--quiet", "-m", "base");
            var origin = Path.Combine(Root, "origin.git");
            Git(Root, "clone", "--quiet", "--bare", Repo, origin);
            Git(Repo, "remote", "add", "origin", origin);
            Config = new FactoryConfig { MaxAttempts = maxAttempts, MaxReplans = maxReplans, MaxVerifyRepairs = 0,
                MaxNewTasksPerReplan = maxNewTasksPerReplan, MaxReplacedTasksPerRun = maxReplacedTasksPerRun,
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
                            new { severity = "must", criterion = "AC1", criterionEvidence = new { kind = "defect", trigger = "Partial implementation is used", failure = "Required behavior fails" }, file = "seed.txt", line = 1, problem = _partialReviews == 1 ? "old blocker" : "remaining blocker", fix = "Prove the missing case",
                                planConflict = ReportPlanConflict ? new { task = 2, owner = 3, prerequisite = "Versioned schema in Following", whyBefore = "Partial cannot read prior records before the migration in Following." } : null },
                            new { severity = "should", file = "seed.txt", line = 2, problem = "advice only", fix = "optional" } };
                        if (twoBlockers) findings.Add(new { severity = "must", criterion = "AC1", criterionEvidence = new { kind = "defect", trigger = "The edge case occurs", failure = "Required behavior fails" }, file = "seed.txt", line = 1,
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
            Notifier = new() { WaitTimeout = RunWaitTimeout };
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
}
