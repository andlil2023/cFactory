using System.Text;
using System.Text.Json;
using CFactory.Core;
using CFactory.Storage;
using Microsoft.Data.Sqlite;

namespace CFactory.Core.Tests;

internal sealed class TaskRecoveryHarness : IAsyncDisposable
{
    private const string Investigation = """
        {"summary":"S","criteria":[{"id":"AC1","text":"works","check":"review"}],"gaps":[],
        "tasks":[{"title":"Accepted","description":"first","criteria":["AC1"]},
        {"title":"Partial","description":"second","criteria":["AC1"]},
        {"title":"Following","description":"third","criteria":["AC1"]}]}
        """;
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "cf-recovery-" + Guid.NewGuid().ToString("N"));
    public string Database => Path.Combine(Root, "factory.db");
    public RecoveryWorkspaceProvider Workspaces { get; } = new();
    public FakeAgentRunner Runner { get; } = new() { AnswersInvestigation = false };
    public FakeCommandRunner Commands { get; } = new();
    public RecordingNotifier Notifier { get; private set; } = new();
    public SqliteRunStore Store { get; private set; }
    public RunScheduler Scheduler { get; private set; } = null!;
    private readonly FactoryConfig _config;
    private CancellationTokenSource _stop = new();
    private Task _loop = Task.CompletedTask;
    private string _title = "";
    private int _partialCalls;
    private int _partialReviews;
    private int _taskNumber;

    public FactoryConfig Config => _config;

    internal TaskProofReader ReadTaskProof { get; set; } = TaskExecutionProof.Missing;
    internal TimeProvider PolicyWriteClock { get; init; } = TimeProvider.System;

    public TaskRecoveryHarness(bool replanScenario = false, int maxReplans = 0, bool verify = true, int? maxReplacedTasksPerRun = null,
        int maxVerifyRepairs = 0, bool autoFinalVerificationRetry = true)
    {
        var repo = Path.Combine(Root, "repo");
        Directory.CreateDirectory(repo);
        Workspaces.SeedFiles["seed.txt"] = Encoding.UTF8.GetBytes("base\n");
        _config = new FactoryConfig { MaxAttempts = 2, MaxReplans = maxReplans, MaxVerifyRepairs = maxVerifyRepairs,
            AutoFinalVerificationRetry = autoFinalVerificationRetry,
            Repos = new() { ["r"] = new RepoConfig { Path = repo, BaseBranch = "main", Verify = verify ? [new() { Name = "verify", Command = "check" }] : [] } },
            Reviewers = [new() { Name = "acceptance" }] };
        if (maxReplacedTasksPerRun is { } cap) _config = _config with { MaxReplacedTasksPerRun = cap };
        Store = new(Database, TimeProvider.System);
        Runner.Handler = (call, _, _) =>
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
                _taskNumber = task.RootElement.GetProperty("number").GetInt32();
                if (_title == "Accepted") File.WriteAllText(Path.Combine(request.WorkingDirectory, "accepted.txt"), "accepted\n");
                else if (_title == "Partial")
                {
                    _partialCalls++;
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "seed.txt"), $"partial {_partialCalls}\n");
                    File.WriteAllText(Path.Combine(request.WorkingDirectory, "partial.txt"), $"untracked {_partialCalls}\n");
                    success = replanScenario || _partialCalls < 2;
                }
                response = "implementation edited files";
                if (request.Prompt.Contains("<task_review_checklist>"))
                {
                    using var checklist = JsonDocument.Parse(request.Prompt.Split("<task_review_checklist>")[1].Split("</task_review_checklist>")[0]);
                    response = JsonSerializer.Serialize(new { dispositions = checklist.RootElement.EnumerateArray().Select(e => new
                    { id = e.GetProperty("id").GetString(), status = "addressed", change = "Synthetic repair", reference = "partial bytes" }).ToArray() });
                }
            }
            else if (request.Role == "review")
            {
                if (replanScenario && request.Prompt.StartsWith("## Your focus", StringComparison.Ordinal))
                    response = """{"summary":"final accepted","criteria":[{"id":"AC1","met":true,"reason":"fresh proof"}],"findings":[]}""";
                else if (replanScenario && _title == "Partial")
                {
                    _partialReviews++;
                    response = JsonSerializer.Serialize(new { summary = "rejected case", findings = new object[] {
                        new { severity = "must", criterion = "AC1", criterionEvidence = new { kind = "defect", trigger = "Partial implementation is used", failure = "The required behavior fails" }, file = "seed.txt", line = 1, problem = _partialReviews == 1 ? "old blocker" : "remaining blocker", fix = "Prove the missing case",
                            planConflict = new { task = _taskNumber, owner = (int?)null, prerequisite = "Versioned storage schema", whyBefore = "Partial cannot read prior records until a separate migration exists." } },
                        new { severity = "should", file = "seed.txt", line = 2, problem = "advice only", fix = "optional" },
                        new { severity = "must", criterion = "AC1", criterionEvidence = new { kind = "defect", trigger = "The edge case is used", failure = "The required behavior fails" }, file = "seed.txt", line = 1, problem = $"Missing edge case {_partialReviews}", fix = "Cover edge case" } } });
                }
                else response = _title == "Partial" ? """{"summary":"rejected","findings":[{"severity":"must","criterion":"AC1","criterionEvidence":{"kind":"defect","trigger":"Partial implementation is used","failure":"The required behavior fails"},"file":"seed.txt","line":1,"problem":"blocker","fix":"prove it"}]}"""
                    : """{"summary":"passed","findings":[]}""";
            }
            return Task.FromResult(new AgentResult(success, success ? null : "provider connection interrupted", 1, 1, response));
        };
    }

    private void CreateScheduler(IWorkspaceProvider? provider = null)
    {
        provider ??= Workspaces;
        var pipelines = new PipelineSelector(Store, provider, _config, Path.Combine(Root, "trees"), Commands,
            new RulesLocation(Path.Combine(Root, "rules"), false));
        Store.PolicyWriteTimeProvider = PolicyWriteClock;
        Scheduler = new(Store, Runner, pipelines, provider, _config, Notifier, Root, passRetryDelay: TimeSpan.Zero)
            { ReadTaskProof = ReadTaskProof, PolicyWriteTimeProvider = PolicyWriteClock };
    }
    public void UseWorkspaces(IWorkspaceProvider provider) => CreateScheduler(provider);
    public void Start() => _loop = Scheduler.RunLoopAsync(_stop.Token);
    internal Task Loop => _loop;
    public async Task<Run> FailAsync(RunState expectedState = RunState.Failed, string pbi = "PBI")
    {
        await Store.InitializeAsync();
        CreateScheduler();
        var run = await Scheduler.SubmitAsync("text", "recovery", pbi, "r");
        _loop = Scheduler.RunLoopAsync(_stop.Token);
        await Notifier.WaitForRunStateAsync(run.Id, expectedState);
        return (await Store.GetRunAsync(run.Id))!;
    }
    public async Task<TaskRecoveryRequest> RequestAsync(Run run)
    {
        var source = await TaskRecoveryPlan.SourceAsync(Store, run);
        Assert.True(source is not null, run.FailureReason);
        return new(TaskRecoveryMode.Resume, source);
    }
    public async Task ReopenAsync()
    {
        _stop.Cancel();
        await _loop;
        _stop.Dispose();
        _stop = new();
        _loop = Task.CompletedTask;
        await Store.DisposeAsync();
        Store = new(Database, TimeProvider.System);
        await Store.InitializeAsync();
        Notifier = new();
        CreateScheduler();
    }
    public async ValueTask DisposeAsync()
    {
        Exception? failure = null;
        try { _stop.Cancel(); await _loop; }
        catch (Exception ex) { failure = ex; }
        try { _stop.Dispose(); }
        catch (Exception ex) { failure ??= ex; }
        try { await Store.DisposeAsync(); }
        catch (Exception ex) { failure ??= ex; }
        try
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) Directory.Delete(Root, true);
        }
        catch (Exception ex) { failure ??= ex; }
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
