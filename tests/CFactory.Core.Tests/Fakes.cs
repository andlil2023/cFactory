using CFactory.Core;

namespace CFactory.Core.Tests;

public sealed class InMemoryBenchStore(InMemoryRunStore runs) : IBenchStore
{
    private readonly object _lock = new();
    private readonly List<BenchRun> _benches = [];
    private readonly List<BenchItem> _items = [];

    public Task<BenchRun> CreateBenchAsync(string? label, int k, string configJson, IReadOnlyList<BenchRunSpec> specs)
    {
        lock (_lock)
        {
            var bench = new BenchRun(_benches.Count + 1, label, k, configJson, DateTimeOffset.UtcNow, null);
            _benches.Add(bench);
            foreach (var s in specs)
            {
                var run = runs.AddBenchRun($"bench:{s.CaseName}#{s.Iteration}", s.Title, s.Snapshot, s.Repo, s.RepoPath,
                    s.BaseCommit, bench.Id, s.AgentBackend, s.HostingProvider, s.GitHubRepository);
                _items.Add(new BenchItem(bench.Id, s.CaseName, s.Iteration, run.Id, null, null));
            }
            return Task.FromResult(bench);
        }
    }

    public Task<BenchRun?> GetBenchAsync(long id)
    {
        lock (_lock) return Task.FromResult(_benches.FirstOrDefault(b => b.Id == id));
    }

    public Task<IReadOnlyList<BenchRun>> ListBenchesAsync()
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<BenchRun>>([.. _benches]);
    }

    public Task<IReadOnlyList<BenchItem>> ListBenchItemsAsync(long benchId)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<BenchItem>>(
                [.. _items.Where(i => i.BenchId == benchId).OrderBy(i => i.CaseName, StringComparer.Ordinal).ThenBy(i => i.Iteration)]);
    }

    public Task SetBenchItemResultAsync(long benchId, string caseName, int iteration, string result, string? gradeJson)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(i => i.BenchId == benchId && i.CaseName == caseName && i.Iteration == iteration);
            if (index < 0) throw new KeyNotFoundException($"Benchmark {benchId} has no item {caseName}#{iteration}.");
            _items[index] = _items[index] with { Result = result, GradeJson = gradeJson };
            return Task.CompletedTask;
        }
    }

    public Task SetBenchFinishedAsync(long benchId)
    {
        lock (_lock)
        {
            var index = _benches.FindIndex(b => b.Id == benchId);
            if (index >= 0 && _benches[index].FinishedAt is null)
                _benches[index] = _benches[index] with { FinishedAt = DateTimeOffset.UtcNow };
            return Task.CompletedTask;
        }
    }
}

public class InMemoryRunStore : IRunStore, IAlreadySatisfiedStore, IPassHistoryStore, IRuleSnapshotStore, IRequestPolicyStore, IReviewVerdictStore, IArtifactPolicyStore, IPanelRepairAssignmentReader
{
    private readonly Dictionary<long, ArtifactPolicyCapture> _artifactPolicies = [];
    public Task<ArtifactPolicyCapture?> GetArtifactPolicyAsync(long runId)
    {
        lock (_lock) return Task.FromResult(_artifactPolicies.GetValueOrDefault(runId));
    }
    public Task<ArtifactPolicyCapture> CaptureArtifactPolicyAsync(long runId, ArtifactPolicySnapshot candidate)
    {
        lock (_lock)
        {
            _artifactPolicies.TryAdd(runId, new ArtifactPolicyCapture(candidate, ArtifactPolicyOrigin.Native, DateTimeOffset.UtcNow));
            return Task.FromResult(_artifactPolicies[runId]);
        }
    }
    private readonly Dictionary<(long Run, int? TaskNumber, int Attempt), VerdictAudit> _audits = [];

    public Task<bool> HasVerdictAuditAsync(long runId, int? taskNumber, int attempt)
    {
        lock (_lock) return Task.FromResult(_audits.ContainsKey((runId, taskNumber, attempt)));
    }

    public Task<bool> TryRecordVerdictAsync(long runId, VerdictAudit audit)
    {
        lock (_lock) return Task.FromResult(_audits.TryAdd((runId, audit.TaskNumber, audit.Attempt), audit));
    }

    public Task BindCorrectionAsync(AgentExecution execution)
    {
        lock (_lock)
        {
            var key = (execution.RunId, execution.Task, execution.Attempt);
            var prior = _audits[key];
            if (prior.Status != "pending" || prior.CorrectionExecutionId is not null) throw new InvalidOperationException();
            _audits[key] = prior with { CorrectionExecutionId = execution.Id };
        }
        return Task.CompletedTask;
    }

    public Task CompleteCorrectionAsync(long runId, VerdictAudit audit)
    {
        lock (_lock)
        {
            var key = (runId, audit.TaskNumber, audit.Attempt);
            var prior = _audits[key];
            if (prior.Status != "pending" || prior.ReviewExecutionId != audit.ReviewExecutionId)
                throw new InvalidOperationException();
            _audits[key] = audit;
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VerdictAudit>> ListVerdictAuditsAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<VerdictAudit>>(
            [.. _audits.Where(p => p.Key.Run == runId).Select(p => p.Value)]);
    }

    private readonly object _lock = new();
    private readonly Dictionary<long, RequestPolicyReceipt> _requestPolicies = [];

    public Func<RequestPolicyReceipt, Task>? BeforeSavingRequestPolicy { get; set; }

    public async Task SaveRequestPolicyAsync(RequestPolicyReceipt receipt, CancellationToken ct = default)
    {
        if (BeforeSavingRequestPolicy is { } before) await before(receipt);
        lock (_lock)
        {
            ct.ThrowIfCancellationRequested();
            _requestPolicies[receipt.ExecutionId] = receipt;
        }
    }

    public Task<IReadOnlyList<RequestPolicyReceipt>> ListRequestPoliciesAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<RequestPolicyReceipt>>(
            [.. _executions.Where(e => e.RunId == runId && _requestPolicies.ContainsKey(e.Id)).Select(e => _requestPolicies[e.Id])]);
    }
    private readonly Dictionary<long, RuleSnapshot> _ruleSnapshots = [];

    public Task<RuleSnapshot?> GetRuleSnapshotAsync(long runId)
    {
        lock (_lock) return Task.FromResult(_ruleSnapshots.GetValueOrDefault(runId));
    }

    public Task<RuleSnapshot> CaptureRuleSnapshotAsync(long runId, RuleSnapshot candidate)
    {
        lock (_lock)
        {
            _ruleSnapshots.TryAdd(runId, candidate);
            return Task.FromResult(_ruleSnapshots[runId]);
        }
    }
    private readonly Dictionary<(long, int?), string> _passHistory = [];
    public Task<string?> GetPassHistoryAsync(long runId, int? task)
    {
        lock (_lock) return Task.FromResult(_passHistory.GetValueOrDefault((runId, task)));
    }
    public bool FailPassHistoryWrites { get; set; }
    public Task SetPassHistoryAsync(long runId, int? task, string? history)
    {
        if (FailPassHistoryWrites) throw new InvalidOperationException("history write failed");
        lock (_lock)
        {
            if (history is null) _passHistory.Remove((runId, task));
            else _passHistory[(runId, task)] = history;
        }
        return Task.CompletedTask;
    }
    private readonly List<Run> _runs = [];
    private readonly List<AgentExecution> _executions = [];
    private readonly List<OutputEvent> _outputs = [];
    private readonly List<(long RunId, StoredFeedback Feedback)> _feedback = [];
    private readonly List<(long RunId, Review Review)> _reviews = [];
    private readonly HashSet<(long RunId, int Round)> _legacyReviewRounds = [];

    public Task RecordEmptyLegacyReviewRoundAsync(long runId, int round)
    {
        lock (_lock) _legacyReviewRounds.Add((runId, round));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<LegacyReviewRoundEvidence>> ListLegacyReviewRoundEvidenceAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<LegacyReviewRoundEvidence>>(
            [.. _legacyReviewRounds.Where(r => r.RunId == runId).OrderBy(r => r.Round).Select(r => new LegacyReviewRoundEvidence(r.Round, true))]);
    }
    private readonly Dictionary<long, Specification> _specifications = [];
    private readonly List<(long RunId, PlanTask Task)> _tasks = [];
    private readonly Dictionary<(long, int), PanelRepairAssignment> _panelAssignments = [];

    public Task<PanelRepairAssignment?> GetPanelRepairAssignmentAsync(long runId, int taskNumber)
    {
        lock (_lock) return Task.FromResult(_panelAssignments.GetValueOrDefault((runId, taskNumber)));
    }
    private readonly List<(long RunId, Replan Replan)> _replans = [];
    private long _nextRunId = 1;
    private long _nextExecutionId = 1;

    public Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null,
        long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode,
        string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null)
    {
        lock (_lock) return Task.FromResult(AddRun(source, title, snapshot, RunState.Queued, repo, repoPath, proceedsFrom,
            agentBackend, hostingProvider, githubRepository));
    }

    /// <summary>Seeds a run directly in the given state (Running also sets StartedAt).</summary>
    public Run SeedRun(string title, string text, RunState state)
    {
        lock (_lock) return AddRun("text", title, PbiSnapshot.Create(text), state);
    }

    /// <summary>Seeds a Queued run whose snapshot text does not match its hash.</summary>
    public Run SeedTamperedRun(string title, string text)
    {
        lock (_lock) return AddRun("text", title, new PbiSnapshot(text, "0000"), RunState.Queued);
    }

    /// <summary>Adds a Queued benchmark run with its base commit and benchmark id.</summary>
    public Run AddBenchRun(string source, string title, PbiSnapshot snapshot, string repo, string repoPath,
        string baseCommit, long benchId, string agentBackend = AgentBackends.ClaudeCode,
        string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null)
    {
        lock (_lock)
        {
            var run = AddRun(source, title, snapshot, RunState.Queued, repo, repoPath, agentBackend: agentBackend,
                hostingProvider: hostingProvider, githubRepository: githubRepository);
            run = run with { BaseCommit = baseCommit, BenchId = benchId };
            _runs[_runs.FindIndex(r => r.Id == run.Id)] = run;
            return run;
        }
    }

    public AgentExecution SeedExecution(long runId, string stage, string role, string model)
    {
        lock (_lock) return AddExecution(runId, stage, role, model);
    }

    private Run AddRun(string source, string title, PbiSnapshot snapshot, RunState state, string? repo = null, string? repoPath = null,
        long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode,
        string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null)
    {
        var now = DateTimeOffset.UtcNow;
        var run = new Run(_nextRunId++, source, title, snapshot, state, null, now,
            state == RunState.Queued ? null : now, null, repo, repoPath, ProceedsFrom: proceedsFrom, AgentBackend: agentBackend,
            HostingProvider: hostingProvider, GitHubRepository: githubRepository);
        _runs.Add(run);
        return run;
    }

    private AgentExecution AddExecution(long runId, string stage, string role, string model, int attempt = 1, int? task = null)
    {
        var backend = role == "factory" ? null : _runs.FirstOrDefault(r => r.Id == runId)?.AgentBackend;
        var execution = new AgentExecution(_nextExecutionId++, runId, stage, role, model,
            ExecutionState.Running, DateTimeOffset.UtcNow, null, 0, 0, null, attempt, task,
            AgentBackend: backend, Provider: backend == AgentBackends.Pi ? AgentBackends.OpenAi : null);
        _executions.Add(execution);
        return execution;
    }

    public Task<Run?> GetRunAsync(long id)
    {
        lock (_lock) return Task.FromResult(_runs.FirstOrDefault(r => r.Id == id));
    }

    public Task<IReadOnlyList<Run>> ListRunsAsync()
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<Run>>([.. _runs.OrderBy(r => r.Id)]);
    }

    public Task<Run?> SetRunHeldAsync(long id, bool isHeld)
    {
        lock (_lock)
        {
            var index = _runs.FindIndex(r => r.Id == id && r.State == RunState.Queued);
            if (index < 0) return Task.FromResult<Run?>(null);
            return Task.FromResult<Run?>(_runs[index] = _runs[index] with { IsHeld = isHeld });
        }
    }

    public Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null)
    {
        lock (_lock)
        {
            var index = _runs.FindIndex(r => r.Id == id);
            if (index < 0) throw new InvalidOperationException($"Run {id} not found.");
            var run = _runs[index];
            if (!RunTransitions.CanTransition(run.State, state))
                throw new InvalidOperationException($"Illegal transition {run.State} -> {state}.");
            if (state == RunState.Running && run.IsHeld)
                throw new InvalidOperationException($"Held run {id} cannot start until it is unheld.");

            var now = DateTimeOffset.UtcNow;
            var updated = run with
            {
                State = state,
                FailureReason = failureReason,
                StartedAt = state == RunState.Running ? run.StartedAt ?? now : run.StartedAt,
                FinishedAt = state is RunState.Succeeded or RunState.Failed or RunState.Stopped or RunState.NeedsClarification ? now : run.FinishedAt,
                ResumeAt = null,
                IsHeld = false,
            };
            _runs[index] = updated;
            if (run.State == RunState.Paused && state != RunState.Paused)
                for (var i = 0; i < _pauses.Count; i++)
                    if (_pauses[i].RunId == id && _pauses[i].ResumedAt is null)
                        _pauses[i] = _pauses[i] with { ResumedAt = now };
            return Task.FromResult(updated);
        }
    }

    public bool FailPause { get; set; }
    public Task<Run> PauseRunAsync(long id, DateTimeOffset resumeAt)
    {
        if (FailPause) throw new InvalidOperationException("pause failed");
        lock (_lock)
        {
            var index = _runs.FindIndex(r => r.Id == id);
            if (index < 0) throw new InvalidOperationException($"Run {id} not found.");
            var run = _runs[index];
            if (!RunTransitions.CanTransition(run.State, RunState.Paused))
                throw new InvalidOperationException($"Illegal transition {run.State} -> Paused.");
            _pauses.Add(new RunPause(id, DateTimeOffset.UtcNow, null, "usage limit"));
            return Task.FromResult(_runs[index] = run with { State = RunState.Paused, FailureReason = null, ResumeAt = resumeAt });
        }
    }

    private readonly List<RunPause> _pauses = [];
    private readonly List<Intervention> _interventions = [];

    public Task AddInterventionAsync(long runId, string kind, string? note = null)
    {
        lock (_lock)
        {
            _interventions.Add(new Intervention(_interventions.Count + 1, runId, kind, DateTimeOffset.UtcNow, note));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<Intervention>> ListInterventionsAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<Intervention>>([.. _interventions.Where(i => i.RunId == runId)]);
    }

    public Task<IReadOnlyList<RunPause>> ListPausesAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<RunPause>>([.. _pauses.Where(p => p.RunId == runId)]);
    }

    public Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1,
        int? task = null)
    {
        lock (_lock) return Task.FromResult(AddExecution(runId, stage, role, model, attempt, task));
    }

    private Run UpdateRun(long id, Func<Run, Run> change)
    {
        var index = _runs.FindIndex(r => r.Id == id);
        if (index < 0) throw new InvalidOperationException($"Run {id} not found.");
        return _runs[index] = change(_runs[index]);
    }

    public Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath, string? baseCommit = null)
    {
        lock (_lock) return Task.FromResult(UpdateRun(id, r => r with
        {
            Branch = branch, WorktreePath = worktreePath, BaseCommit = baseCommit ?? r.BaseCommit,
        }));
    }

    public Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles)
    {
        lock (_lock) return Task.FromResult(UpdateRun(id, r => r with { CommitSha = commitSha, ChangedFiles = [.. changedFiles] }));
    }

    public Task<Run> ClearRunWorktreeAsync(long id)
    {
        lock (_lock) return Task.FromResult(UpdateRun(id, r => r with { WorktreePath = null }));
    }

    public Task<Run> SetRunPullRequestAsync(long id, long pullRequestId, string pullRequestUrl)
    {
        lock (_lock)
        {
            if (_runs.FirstOrDefault(r => r.Id == id) is { PullRequestId: not null })
                throw new InvalidOperationException($"Run {id} already has a pull request.");
            return Task.FromResult(UpdateRun(id, r => r with { PullRequestId = pullRequestId, PullRequestUrl = pullRequestUrl }));
        }
    }

    public Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            _feedback.Add((runId, new StoredFeedback(step, task, feedback)));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null,
        int? task = null)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<(string Step, AttemptFeedback Feedback)>>(
                [.. _feedback.Where(f => f.RunId == runId && (step is null || f.Feedback.Step == step)
                        && (task is null || f.Feedback.Task == task))
                    .Select(f => (f.Feedback.Step, f.Feedback.Feedback))]);
    }

    public Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<StoredFeedback>>([.. _feedback.Where(f => f.RunId == runId).Select(f => f.Feedback)]);
    }

    private long _nextReviewId = 1;
    private readonly List<(long RunId, ReviewDecision Decision)> _decisions = [];

    public Task<long> AddReviewAsync(long runId, Review review)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            var id = _nextReviewId++;
            _reviews.Add((runId, review with { At = DateTimeOffset.UtcNow, Id = id }));
            return Task.FromResult(id);
        }
    }

    public Task AddReviewDecisionAsync(long runId, ReviewDecision decision)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            _decisions.Add((runId, decision with { At = DateTimeOffset.UtcNow }));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<ReviewDecision>>([.. _decisions.Where(d => d.RunId == runId).Select(d => d.Decision)]);
    }

    public Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation)
    {
        lock (_lock) return Task.FromResult(UpdateTask(runId, number, t => t with { Explanation = explanation }));
    }

    public Task<IReadOnlyList<Review>> ListReviewsAsync(long runId)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<Review>>([.. _reviews.Where(r => r.RunId == runId).Select(r => r.Review)]);
    }

    private readonly Dictionary<long, List<VerifyResult>> _verifyResults = [];

    public Task ReplaceVerifyResultsAsync(long runId, IReadOnlyList<VerifyResult> results)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            _verifyResults[runId] = [.. results];
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<VerifyResult>> ListVerifyResultsAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<VerifyResult>>([.. _verifyResults.GetValueOrDefault(runId) ?? []]);
    }

    public Task AddSpecificationAsync(long runId, Specification specification)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            if (!_specifications.TryAdd(runId, specification with { At = DateTimeOffset.UtcNow }))
                throw new InvalidOperationException($"Run {runId} already has a specification.");
            return Task.CompletedTask;
        }
    }

    public Task<Specification?> GetSpecificationAsync(long runId)
    {
        lock (_lock) return Task.FromResult(_specifications.GetValueOrDefault(runId));
    }

    public Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts)
    {
        lock (_lock) return Task.FromResult(AddTasks(runId, plan, drafts));
    }

    public Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            for (var i = 0; i < _tasks.Count; i++)
                if (_tasks[i].RunId == runId && _tasks[i].Task.State is TaskState.Pending or TaskState.Blocked)
                    _tasks[i] = (runId, _tasks[i].Task with { State = TaskState.Replaced });
            return Task.FromResult(AddTasks(runId, plan, drafts));
        }
    }

    public Task<IReadOnlyList<PlanTask>> ReplaceTasksAsync(long runId, int plan, IReadOnlyList<int> replaceNumbers,
        IReadOnlyList<TaskDraft> drafts)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            for (var i = 0; i < _tasks.Count; i++)
                if (_tasks[i].RunId == runId
                    && (_tasks[i].Task.State == TaskState.Pending || replaceNumbers.Contains(_tasks[i].Task.Number)))
                    _tasks[i] = (runId, _tasks[i].Task with { State = TaskState.Replaced });
            return Task.FromResult(AddTasks(runId, plan, drafts));
        }
    }

    private IReadOnlyList<PlanTask> AddTasks(long runId, int plan, IReadOnlyList<TaskDraft> drafts)
    {
        if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
        var next = _tasks.Where(t => t.RunId == runId).Select(t => t.Task.Number).DefaultIfEmpty(0).Max() + 1;
        var added = drafts.Select((d, i) => new PlanTask(next + i, plan, d.Title, d.Description, [.. d.Criteria], [.. d.Areas],
                d.BlockedOn is null ? TaskState.Pending : TaskState.Blocked, FixRound: d.FixRound,
                BlockedOn: d.BlockedOn, BlockedReason: d.BlockedOn is null ? null : d.BlockedReason, Evidence: d.Evidence, AssignedBlockers: d.AssignedBlockers))
            .ToList();
        _tasks.AddRange(added.Select(t => (runId, t)));
        for (var i = 0; i < drafts.Count; i++)
            if (drafts[i].PanelAssignment is { } assignment) _panelAssignments.Add((runId, added[i].Number), assignment);
        return added;
    }

    private readonly List<(long RunId, RunUnblock Unblock)> _unblocks = [];

    public Task<Run> UnblockTasksAsync(long runId, string? note)
    {
        lock (_lock)
        {
            var index = _runs.FindIndex(r => r.Id == runId);
            if (index < 0) throw new KeyNotFoundException($"Run {runId} not found.");
            if (!RunTransitions.CanTransition(_runs[index].State, RunState.Queued))
                throw new InvalidOperationException($"Illegal transition {_runs[index].State} -> {RunState.Queued}.");
            var text = string.IsNullOrWhiteSpace(note) ? null : note;
            for (var i = 0; i < _tasks.Count; i++)
            {
                if (_tasks[i].RunId != runId || _tasks[i].Task.State != TaskState.Blocked) continue;
                var task = _tasks[i].Task;
                _tasks[i] = (runId, task with
                {
                    State = TaskState.Pending,
                    Description = text is null ? task.Description : $"{task.Description}\n\nDeveloper's note on unblock: {text}",
                });
            }
            _unblocks.Add((runId, new RunUnblock(text, DateTimeOffset.UtcNow)));
            _runs[index] = _runs[index] with { State = RunState.Queued, FailureReason = null, ResumeAt = null };
            return Task.FromResult(_runs[index]);
        }
    }

    public Task<IReadOnlyList<RunUnblock>> ListUnblocksAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<RunUnblock>>([.. _unblocks.Where(u => u.RunId == runId).Select(u => u.Unblock)]);
    }

    public Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId)
    {
        lock (_lock)
            return Task.FromResult<IReadOnlyList<PlanTask>>([.. _tasks.Where(t => t.RunId == runId).Select(t => t.Task).OrderBy(t => t.Number)]);
    }

    public Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state)
    {
        lock (_lock) return Task.FromResult(UpdateTask(runId, number, t => t with { State = state }));
    }

    public Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles,
        int? linesAdded = null, int? linesRemoved = null)
    {
        lock (_lock)
            return Task.FromResult(UpdateTask(runId, number,
                t => t with { State = TaskState.Done, CommitSha = commitSha, ChangedFiles = [.. changedFiles],
                    LinesAdded = linesAdded, LinesRemoved = linesRemoved }));
    }

    public Task<PlanTask> CompleteAlreadySatisfiedAsync(long runId, int task, SatisfactionRecord evidence)
    {
        lock (_lock)
        {
            var run = _runs.First(r => r.Id == runId);
            if (run.State != RunState.Running || (run.CommitSha is not null && run.CommitSha != evidence.Candidate))
                throw new InvalidOperationException("Candidate is no longer eligible.");
            var result = UpdateTask(runId, task, t =>
            {
                if (t.State != TaskState.Running || t.FixRound is not null)
                    throw new InvalidOperationException("Task is not eligible.");
                return t with { State = TaskState.Done, CommitSha = null, ChangedFiles = [], LinesAdded = 0,
                    LinesRemoved = 0, Explanation = SatisfactionRecord.Encode(evidence) };
            });
            if (run.CommitSha is null) UpdateRun(runId, r => r with { CommitSha = evidence.Candidate, ChangedFiles = [] });
            return Task.FromResult(result);
        }
    }

    private PlanTask UpdateTask(long runId, int number, Func<PlanTask, PlanTask> change)
    {
        var index = _tasks.FindIndex(t => t.RunId == runId && t.Task.Number == number);
        if (index < 0) throw new KeyNotFoundException($"Task {number} of run {runId} not found.");
        var updated = change(_tasks[index].Task);
        _tasks[index] = (runId, updated);
        return updated;
    }

    public Task AddReplanAsync(long runId, Replan replan)
    {
        lock (_lock)
        {
            if (!_runs.Any(r => r.Id == runId)) throw new KeyNotFoundException($"Run {runId} not found.");
            _replans.Add((runId, replan with { Met = [.. replan.Met], At = DateTimeOffset.UtcNow }));
            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<Replan>> ListReplansAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<Replan>>([.. _replans.Where(r => r.RunId == runId).Select(r => r.Replan)]);
    }

    private readonly Dictionary<long, PrOutcome> _prOutcomes = [];

    public virtual Task<PrOutcome?> GetPrOutcomeAsync(long runId)
    {
        lock (_lock) return Task.FromResult(_prOutcomes.GetValueOrDefault(runId));
    }

    public Task UpsertPrOutcomeAsync(PrOutcome outcome)
    {
        lock (_lock) _prOutcomes[outcome.RunId] = outcome;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PrOutcome>> ListPrOutcomesAsync()
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<PrOutcome>>([.. _prOutcomes.Values.OrderBy(o => o.RunId)]);
    }

    public Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error,
        ExecutionUsage? usage = null)
    {
        lock (_lock)
        {
            var index = _executions.FindIndex(e => e.Id == executionId);
            if (index < 0) throw new InvalidOperationException($"Execution {executionId} not found.");
            var updated = _executions[index] with
            {
                CacheCreationTokens = usage?.CacheCreationTokens,
                CacheReadTokens = usage?.CacheReadTokens,
                CostUsd = usage?.CostUsd,
                Turns = usage?.Turns,
                ApiDurationMs = usage?.ApiDurationMs,
                State = state,
                FinishedAt = DateTimeOffset.UtcNow,
                InputTokens = inputTokens,
                OutputTokens = outputTokens,
                Error = error,
            };
            _executions[index] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text)
    {
        lock (_lock)
        {
            var seq = _outputs.Count(o => o.ExecutionId == executionId) + 1;
            var output = new OutputEvent(executionId, seq, DateTimeOffset.UtcNow, kind, text);
            _outputs.Add(output);
            return Task.FromResult(output);
        }
    }

    public Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<AgentExecution>>([.. _executions.Where(e => e.RunId == runId).OrderBy(e => e.Id)]);
    }

    public Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId)
    {
        lock (_lock) return Task.FromResult<IReadOnlyList<OutputEvent>>([.. _outputs.Where(o => o.ExecutionId == executionId).OrderBy(o => o.Seq)]);
    }

    public Task<int> FailInterruptedRunsAsync(string reason)
    {
        lock (_lock)
        {
            var count = 0;
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < _tasks.Count; i++)
            {
                if (_tasks[i].Task.State != TaskState.Running) continue;
                if (_runs.Any(r => r.Id == _tasks[i].RunId && r.State == RunState.Running))
                    _tasks[i] = (_tasks[i].RunId, _tasks[i].Task with { State = TaskState.Stopped });
            }
            for (var i = 0; i < _runs.Count; i++)
            {
                if (_runs[i].State != RunState.Running) continue;
                _runs[i] = _runs[i] with { State = RunState.Failed, FailureReason = reason, FinishedAt = now };
                count++;
            }
            for (var i = 0; i < _executions.Count; i++)
            {
                if (_executions[i].State != ExecutionState.Running) continue;
                if (_runs.Any(r => r.Id == _executions[i].RunId && r.State == RunState.Failed && r.FailureReason == reason))
                    _executions[i] = _executions[i] with { State = ExecutionState.Failed, FinishedAt = now, Error = reason };
            }
            return Task.FromResult(count);
        }
    }
}

public sealed class FakeCall(AgentRequest request, Func<AgentOutput, Task> onOutput)
{
    public AgentRequest Request { get; } = request;
    public Func<AgentOutput, Task> OnOutput { get; } = onOutput;
    public TaskCompletionSource<AgentResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public volatile bool SawCancellation;

    public void Complete(AgentResult result) => Result.TrySetResult(result);
}

/// <summary>
/// By default each call is held until the test completes it; set Handler to script behaviour.
/// While AnswersInvestigation is set (the default), a request with role "investigate" is answered at once with
/// ClearInvestigation and kept out of Calls, Requests and the call numbering: a test that does not care about the
/// investigation scripts only the other calls. Clear it to script the investigation like any other call.
/// </summary>
public sealed class FakeAgentRunner : IAgentRunner
{
    /// <summary>A readable investigation result with one review criterion and no gaps: the run goes on.</summary>
    public static readonly AgentResult ClearInvestigation = new(true, null, 1, 1,
        """{"summary":"Investigated.","criteria":[{"id":"AC1","text":"The PBI is done.","check":"review"}],"gaps":[]}""");

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    private readonly List<FakeCall> _calls = [];
    private readonly List<AgentRequest> _investigations = [];
    private readonly List<TaskCompletionSource<FakeCall>> _slots = [];

    public Func<FakeCall, int, CancellationToken, Task<AgentResult>>? Handler { get; set; }

    public bool AnswersInvestigation { get; set; } = true;

    /// <summary>The investigate requests answered while AnswersInvestigation was set.</summary>
    public IReadOnlyList<AgentRequest> AnsweredInvestigations
    {
        get { lock (_lock) return [.. _investigations]; }
    }

    public IReadOnlyList<FakeCall> Calls
    {
        get { lock (_lock) return [.. _calls]; }
    }

    public IReadOnlyList<AgentRequest> Requests => [.. Calls.Select(c => c.Request)];

    // Scripted replies shaped like an investigation result; the default answer would silently replace them.
    private AgentResult[] _scriptedInvestigations = [];

    /// <summary>Call i returns results[i], repeating the last result.</summary>
    public void Script(params AgentResult[] results)
    {
        _scriptedInvestigations = [.. results.Where(LooksLikeInvestigation)];
        Handler = (_, index, _) => Task.FromResult(results[Math.Min(index, results.Length - 1)]);
    }

    private static bool LooksLikeInvestigation(AgentResult result)
    {
        if (result.FinalText is not { } text) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(text);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                document.RootElement.TryGetProperty("criteria", out _) &&
                !document.RootElement.TryGetProperty("approved", out _); // A review verdict also lists criteria.
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    public async Task<AgentResult> RunAsync(AgentRequest request, Func<AgentOutput, Task> onOutput, CancellationToken ct)
    {
        var call = new FakeCall(request, onOutput);
        int index;
        lock (_lock)
        {
            if (AnswersInvestigation && request.Role == "investigate")
            {
                if (_scriptedInvestigations.Length > 0)
                    throw new InvalidOperationException(
                        "A scripted investigation reply would be ignored: AnswersInvestigation is set, so every investigate " +
                        "request gets ClearInvestigation. Use the Investigating() harness or set Runner.AnswersInvestigation = false.");
                _investigations.Add(request);
                return ClearInvestigation;
            }
            index = _calls.Count;
            _calls.Add(call);
            Slot(index).TrySetResult(call);
        }
        try
        {
            if (Handler is not null) return await Handler(call, index, ct);
            return await call.Result.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            call.SawCancellation = true;
            throw;
        }
    }

    /// <summary>Completes when the runner has received call number <paramref name="index"/> (0-based).</summary>
    public Task<FakeCall> WaitForCallAsync(int index)
    {
        lock (_lock) return Slot(index).Task.WaitAsync(Timeout);
    }

    private TaskCompletionSource<FakeCall> Slot(int index)
    {
        while (_slots.Count <= index)
            _slots.Add(new TaskCompletionSource<FakeCall>(TaskCreationOptions.RunContinuationsAsynchronously));
        return _slots[index];
    }
}

/// <summary>
/// Git-free recovery workspace; keep the instance across scheduler restarts.
/// Uses actual files and retains an accepted baseline and recorded commits.
/// </summary>
public sealed class RecoveryWorkspaceProvider : IWorkspaceProvider, IWorkspaceCheckpointProvider, IWorkspaceCandidateValidator, IWorkspaceCommittedSnapshot
{
    private Dictionary<string, byte[]> baseline = [];
    private Dictionary<string, byte[]> initial = [];
    private readonly Dictionary<string, Dictionary<string, byte[]>> snapshots = [];
    private int generation;
    private Workspace? registered;
    public int UnsafeInspectionCount { get; private set; }
    public List<string> OpenedBases { get; } = [];
    public string Head { get; set; } = "base";
    public bool Unsafe { get; set; }
    public bool CheckpointUnavailable { get; set; }
    public Exception? ResetError { get; set; }
    public Dictionary<string, byte[]> SeedFiles { get; } = [];
    public List<(string Sha, string Message, IReadOnlyList<string> Paths)> Commits { get; } = [];
    private static void Write(string root, string path, byte[] bytes)
    {
        var full = Path.Combine(root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
    }
    private static Dictionary<string, byte[]> Read(Workspace w) => Directory.GetFiles(w.Path, "*", SearchOption.AllDirectories)
        .ToDictionary(p => Path.GetRelativePath(w.Path, p).Replace('\\', '/'), File.ReadAllBytes);
    private static string[] Changes(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) =>
        a.Keys.Union(b.Keys).Where(p => !a.TryGetValue(p, out var x) || !b.TryGetValue(p, out var y) || !x.SequenceEqual(y)).Order().ToArray();
    private static string Identity(Dictionary<string, byte[]> files)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var (path, bytes) in files.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var name = System.Text.Encoding.UTF8.GetBytes(path);
            hash.AppendData(BitConverter.GetBytes(name.Length)); hash.AppendData(name);
            hash.AppendData(BitConverter.GetBytes(bytes.Length)); hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }
    public Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(worktreePath);
        foreach (var (path, bytes) in SeedFiles) Write(worktreePath, path, bytes);
        var w = new Workspace(repoPath, worktreePath, branch, "fake-git-dir", "fake", Head);
        var tree = Read(w);
        baseline = tree;
        initial = tree;
        snapshots[Head] = tree;
        registered = w;
        return Task.FromResult(w);
    }
    public Task<Workspace> OpenAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (registered is null || registered.RepoPath != repoPath || registered.Path != worktreePath || registered.Branch != branch || !Directory.Exists(worktreePath))
            throw new WorkspaceException("workspace unavailable");
        OpenedBases.Add(baseBranch);
        return Task.FromResult(registered);
    }
    public Task VerifyAsync(Workspace workspace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Unsafe) throw new WorkspaceException("workspace tampered: unsafe workspace");
        return Task.CompletedTask;
    }
    public async Task<WorkspaceCheckpoint> ProbeCheckpointAsync(Workspace workspace, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        if (CheckpointUnavailable) throw new WorkspaceException("checkpoint unavailable");
        var id = Identity(Read(workspace));
        return new(workspace.RepoPath, workspace.Path, workspace.GitDir, workspace.Branch, Head, id, id);
    }
    public async Task<string> CommitCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, string message, CancellationToken ct)
    {
        await ValidateCheckpointAsync(workspace, checkpoint, ct);
        return await CommitAllAsync(workspace, message, ct);
    }
    public async Task ValidateCheckpointAsync(Workspace workspace, WorkspaceCheckpoint checkpoint, CancellationToken ct)
    {
        if (await ProbeCheckpointAsync(workspace, ct) != checkpoint) throw new WorkspaceException("checkpoint is stale: workspace identity or contents changed.");
    }
    public async Task ValidateCandidateAsync(Workspace workspace, string commit, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        if (commit != Head || !snapshots.TryGetValue(commit, out var snapshot) || Changes(snapshot, Read(workspace)).Length != 0)
            throw new WorkspaceException("committed candidate is stale or dirty");
    }
    public async Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct)
    {
        if (Unsafe) UnsafeInspectionCount++;
        await VerifyAsync(workspace, ct);
        return Changes(baseline, Read(workspace));
    }
    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        var snapshot = Read(workspace);
        var paths = Changes(baseline, snapshot);
        var next = generation;
        string head;
        do { head = $"commit-{++next}"; } while (snapshots.ContainsKey(head));
        snapshots[head] = snapshot;
        Commits.Add((head, message, paths));
        baseline = snapshot;
        Head = head;
        generation = next;
        return Head;
    }
    public async Task<IReadOnlyList<string>> ChangedFilesAtCommitAsync(Workspace workspace, string commit, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        if (!snapshots.TryGetValue(commit, out var snapshot)) throw new WorkspaceException("unknown committed candidate");
        return Changes(initial, snapshot);
    }
    public async Task<string> DiffAtCommitAsync(Workspace workspace, string commit, CancellationToken ct) =>
        string.Join("\n", await ChangedFilesAtCommitAsync(workspace, commit, ct));
    public async Task<string> DiffAsync(Workspace workspace, CancellationToken ct) => string.Join("\n", await ChangedFilesAsync(workspace, ct));
    public async Task<ReviewDiff> ReviewDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        new(await DiffAsync(workspace, ct), await SnapshotAsync(workspace, ct));
    public async Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        return string.Join("\n", Changes(initial, Read(workspace)));
    }
    public async Task<string?> SnapshotAsync(Workspace workspace, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        return Identity(Read(workspace));
    }
    public async Task ResetAsync(Workspace workspace, CancellationToken ct)
    {
        await VerifyAsync(workspace, ct);
        if (ResetError is not null) throw ResetError;
        foreach (var path in Directory.GetFiles(workspace.Path, "*", SearchOption.AllDirectories)) File.Delete(path);
        foreach (var directory in Directory.GetDirectories(workspace.Path)) Directory.Delete(directory, true);
        foreach (var (path, bytes) in baseline) Write(workspace.Path, path, bytes);
    }
    public Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (registered?.Path != worktreePath || registered.RepoPath != repoPath || (branch is not null && registered.Branch != branch))
            throw new WorkspaceException("workspace unavailable");
        if (Directory.Exists(worktreePath)) Directory.Delete(worktreePath, true);
        registered = null;
        return Task.CompletedTask;
    }
}

/// <summary>Scriptable workspace provider. ChangedFiles entries are returned in order, repeating the last.</summary>
public sealed class FakeWorkspaceProvider : IWorkspaceProvider
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    private readonly List<string> _calls = [];
    private readonly Dictionary<string, TaskCompletionSource> _entered = [];
    private int _changedCalls;

    public List<IReadOnlyList<string>> ChangedFiles { get; set; } = [["a.cs"]];
    /// <summary>Thrown by the named method once it is called.</summary>
    public Dictionary<string, Exception> Throws { get; } = [];
    /// <summary>Thrown by the named method on its Call-th call (1-based) only.</summary>
    public Dictionary<string, (int Call, Exception Error)> ThrowsOnCall { get; } = [];
    /// <summary>The named method waits this long first, honouring cancellation (Timeout.InfiniteTimeSpan holds it until cancelled).</summary>
    public Dictionary<string, TimeSpan> Delays { get; } = [];
    public string CommitSha { get; set; } = "0123456789abcdef0123456789abcdef01234567";
    /// <summary>Returned by DiffAsync.</summary>
    public string Diff { get; set; } = "";
    /// <summary>Returned by DiffFromBaseAsync (call key "diff-base").</summary>
    public string BaseDiff { get; set; } = "";

    /// <summary>Method keys in call order.</summary>
    public IReadOnlyList<string> Calls
    {
        get { lock (_lock) return [.. _calls]; }
    }

    public List<string> CommitMessages { get; } = [];
    public List<(string RepoPath, string WorktreePath, string? Branch)> Removed { get; } = [];

    /// <summary>Completes when the named method has been entered.</summary>
    public Task WaitForCallAsync(string method)
    {
        lock (_lock) return Entered(method).Task.WaitAsync(Timeout);
    }

    /// <summary>The base passed to CreateAsync and OpenAsync, in call order.</summary>
    public List<string> Bases { get; } = [];

    public async Task<Workspace> CreateAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        lock (_lock) Bases.Add(baseBranch);
        await EnterAsync("create", ct);
        return new Workspace(repoPath, worktreePath, branch, Path.Combine(repoPath, ".git", "worktrees", Path.GetFileName(worktreePath)),
            "gitdir: fake");
    }

    public async Task<Workspace> OpenAsync(string repoPath, string baseBranch, string worktreePath, string branch, CancellationToken ct)
    {
        lock (_lock) Bases.Add(baseBranch);
        await EnterAsync("open", ct);
        return new Workspace(repoPath, worktreePath, branch, Path.Combine(repoPath, ".git", "worktrees", Path.GetFileName(worktreePath)),
            "gitdir: fake");
    }

    public Task VerifyAsync(Workspace workspace, CancellationToken ct) => EnterAsync("verify", ct);

    public async Task<IReadOnlyList<string>> ChangedFilesAsync(Workspace workspace, CancellationToken ct)
    {
        await EnterAsync("changed", ct);
        lock (_lock)
        {
            var index = Math.Min(_changedCalls++, ChangedFiles.Count - 1);
            return [.. ChangedFiles[index]];
        }
    }

    public async Task<string> CommitAllAsync(Workspace workspace, string message, CancellationToken ct)
    {
        await EnterAsync("commit", ct);
        lock (_lock) CommitMessages.Add(message);
        return CommitSha;
    }

    /// <summary>Returned by CountLinesAsync; null means unknown.</summary>
    public (int Added, int Removed)? Lines { get; set; }

    public async Task<(int Added, int Removed)?> CountLinesAsync(Workspace workspace, string commitSha, CancellationToken ct)
    {
        await EnterAsync("count-lines", ct);
        return Lines;
    }

    public async Task<string> DiffAsync(Workspace workspace, CancellationToken ct)
    {
        await EnterAsync("diff", ct);
        return Diff;
    }

    public async Task<string> DiffFromBaseAsync(Workspace workspace, CancellationToken ct)
    {
        await EnterAsync("diff-base", ct);
        return BaseDiff;
    }

    /// <summary>Returned by SnapshotAsync: Snapshots[i] on call i, repeating the last entry. Empty means the provider cannot tell (null).</summary>
    public List<string?> Snapshots { get; set; } = [];
    public string? BlockedTree { get; set; }
    public string? ReviewedTree { get; set; }
    public async Task<ReviewDiff> ReviewDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        new(await DiffAsync(workspace, ct), ReviewedTree);
    public Task<ReviewDiff> BlockedCandidateDiffAsync(Workspace workspace, string? previousTree, CancellationToken ct) =>
        Task.FromResult(new ReviewDiff(Diff, BlockedTree, previousTree is null || BlockedTree is null ? null : previousTree == BlockedTree ? "" : "changed"));
    private int _snapshotCalls;
    public Func<string?> VerificationIdentity { get; set; } = () => "fake-candidate";
    public Func<string?>? SnapshotIdentity { get; set; }

    public Task<string?> VerificationCandidateAsync(Workspace workspace, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(VerificationIdentity());
    }

    public Task<string?> SnapshotAsync(Workspace workspace, CancellationToken ct)
    {
        lock (_lock)
            return Task.FromResult(SnapshotIdentity is not null ? SnapshotIdentity() :
                Snapshots.Count == 0 ? null : Snapshots[Math.Min(_snapshotCalls++, Snapshots.Count - 1)]);
    }

    public Task ResetAsync(Workspace workspace, CancellationToken ct) => EnterAsync("reset", ct);

    public async Task RemoveAsync(string repoPath, string worktreePath, string? branch, CancellationToken ct)
    {
        lock (_lock) Removed.Add((repoPath, worktreePath, branch));
        await EnterAsync("remove", ct);
    }

    private async Task EnterAsync(string method, CancellationToken ct)
    {
        TimeSpan? delay;
        Exception? error;
        lock (_lock)
        {
            _calls.Add(method);
            Entered(method).TrySetResult();
            delay = Delays.TryGetValue(method, out var d) ? d : null;
            error = Throws.TryGetValue(method, out var e) ? e : null;
            if (ThrowsOnCall.TryGetValue(method, out var once) && _calls.Count(c => c == method) == once.Call)
                error = once.Error;
        }
        if (delay is { } wait) await Task.Delay(wait, ct);
        ct.ThrowIfCancellationRequested();
        if (error is not null) throw error;
    }

    private TaskCompletionSource Entered(string method)
    {
        if (!_entered.TryGetValue(method, out var signal))
            _entered[method] = signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return signal;
    }
}

/// <summary>
/// How one fake command call behaves: emit Lines, wait Delay (honouring cancellation; Timeout.InfiniteTimeSpan
/// holds it until cancelled), then throw Throws or return ExitCode / TimedOut.
/// </summary>
public sealed record FakeCommand(int? ExitCode = 0, IReadOnlyList<string>? Lines = null, bool TimedOut = false,
    TimeSpan? Delay = null, Exception? Throws = null)
{
    public static FakeCommand Pass(params string[] lines) => new(0, lines);
    public static FakeCommand Fail(int exitCode, params string[] lines) => new(exitCode, lines);
    public static FakeCommand Timeout(params string[] lines) => new(null, lines, TimedOut: true);
    public static FakeCommand Hold() => new(Delay: System.Threading.Timeout.InfiniteTimeSpan);
}

/// <summary>
/// Scriptable command runner. Behaviour is chosen per command line ("file arg1 arg2"): On(line, a, b) makes the
/// first call of that line behave as a, every later one as b. Unscripted commands pass with no output.
/// </summary>
public sealed class FakeCommandRunner : ICommandRunner
{
    private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);
    private readonly object _lock = new();
    public Action<CommandRequest>? OnRun { get; set; }
    /// <summary>Chooses the behaviour of a call whose line has no script, for lines a test cannot predict.</summary>
    public Func<CommandRequest, FakeCommand>? Choose { get; set; }
    private readonly Dictionary<string, IReadOnlyList<FakeCommand>> _scripts = [];
    private readonly Dictionary<string, int> _callsPerLine = [];
    private readonly List<CommandRequest> _requests = [];
    private readonly List<TaskCompletionSource<CommandRequest>> _slots = [];

    public static string CommandLine(CommandRequest request) => string.Join(" ", [request.FileName, .. request.Args]);

    public FakeCommandRunner On(string commandLine, params FakeCommand[] perCall)
    {
        lock (_lock) _scripts[commandLine] = perCall;
        return this;
    }

    /// <summary>Every request, in call order.</summary>
    public IReadOnlyList<CommandRequest> Requests
    {
        get { lock (_lock) return [.. _requests]; }
    }

    public IReadOnlyList<string> CommandLines => [.. Requests.Select(CommandLine)];

    public volatile bool SawCancellation;

    /// <summary>Completes when call number <paramref name="index"/> (0-based) has been received.</summary>
    public Task<CommandRequest> WaitForCallAsync(int index)
    {
        lock (_lock) return Slot(index).Task.WaitAsync(WaitTimeout);
    }

    public async Task<CommandResult> RunAsync(CommandRequest request, Func<string, Task> onLine, CancellationToken ct)
    {
        FakeCommand behaviour;
        lock (_lock)
        {
            var line = CommandLine(request);
            var call = _callsPerLine.GetValueOrDefault(line);
            _callsPerLine[line] = call + 1;
            behaviour = _scripts.TryGetValue(line, out var script) && script.Count > 0
                ? script[Math.Min(call, script.Count - 1)]
                : Choose?.Invoke(request) ?? FakeCommand.Pass();
            _requests.Add(request);
            Slot(_requests.Count - 1).TrySetResult(request);
        }

        ct.ThrowIfCancellationRequested();
        OnRun?.Invoke(request);
        foreach (var line in behaviour.Lines ?? []) await onLine(line);
        try
        {
            if (behaviour.Delay is { } delay) await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
            SawCancellation = true;
            throw;
        }
        if (behaviour.Throws is { } error) throw error;
        return new CommandResult(behaviour.TimedOut ? null : behaviour.ExitCode, behaviour.TimedOut, TimeSpan.FromSeconds(65));
    }

    private TaskCompletionSource<CommandRequest> Slot(int index)
    {
        while (_slots.Count <= index)
            _slots.Add(new TaskCompletionSource<CommandRequest>(TaskCreationOptions.RunContinuationsAsynchronously));
        return _slots[index];
    }
}

/// <summary>Records the lines a check writes; a check that runs an agent is tested through the scheduler instead.</summary>
public sealed class FakeAttemptServices : IAttemptServices
{
    public List<(string Kind, string Text)> Lines { get; } = [];

    public Task WriteAsync(string kind, string text)
    {
        Lines.Add((kind, text));
        return Task.CompletedTask;
    }

    public Task<CheckAgentRun> RunAgentAsync(string stepName, string role, ToolProfile tools, string prompt,
        IReadOnlyList<string> notes, CancellationToken ct) =>
        throw new NotSupportedException("FakeAttemptServices does not run agents.");
}

public sealed class RecordingNotifier : IRunNotifier
{
    // Long enough for a loaded machine; a run that settles in another state fails the wait at once.
    public TimeSpan WaitTimeout { get; init; } = TimeSpan.FromSeconds(30);
    private readonly object _lock = new();
    private readonly List<Run> _runs = [];
    private readonly List<AgentExecution> _executions = [];
    private readonly List<(long RunId, OutputEvent Output)> _outputs = [];
    private readonly List<(Func<bool> Condition, TaskCompletionSource Signal, Func<string?> DeadEnd)> _waiters = [];

    // States a run leaves only by an operator action (retry or resubmit), never on its own.
    private static readonly RunState[] Settled = [RunState.Succeeded, RunState.Failed, RunState.NeedsClarification, RunState.Stopped];

    public bool Throws { get; set; }

    /// <summary>Called with each run change as the scheduler publishes it, before the scheduler goes on.</summary>
    public Action<Run>? OnRunChanged { get; set; }

    public IReadOnlyList<Run> Runs { get { lock (_lock) return [.. _runs]; } }
    public IReadOnlyList<AgentExecution> Executions { get { lock (_lock) return [.. _executions]; } }
    public IReadOnlyList<(long RunId, OutputEvent Output)> Outputs { get { lock (_lock) return [.. _outputs]; } }

    public IReadOnlyList<RunState> StatesOf(long runId) =>
        [.. Runs.Where(r => r.Id == runId).Select(r => r.State)];

    public Task RunChangedAsync(Run run)
    {
        OnRunChanged?.Invoke(run);
        return Record(() => _runs.Add(run));
    }
    public Action<AgentExecution>? OnExecutionChanged { get; set; }
    public Task ExecutionChangedAsync(AgentExecution execution)
    {
        OnExecutionChanged?.Invoke(execution);
        return Record(() => _executions.Add(execution));
    }
    public Task OutputAppendedAsync(long runId, OutputEvent output) => Record(() => _outputs.Add((runId, output)));

    private Task Record(Action add)
    {
        lock (_lock)
        {
            add();
            foreach (var waiter in _waiters.ToList())
            {
                if (waiter.Condition()) waiter.Signal.TrySetResult();
                else if (waiter.DeadEnd() is { } reason) waiter.Signal.TrySetException(new InvalidOperationException(reason));
                else continue;
                _waiters.Remove(waiter);
            }
        }
        if (Throws) throw new InvalidOperationException("notifier boom");
        return Task.CompletedTask;
    }

    /// <summary>Completes when the run has reached <paramref name="state"/>. Fails at once, naming the actual state and failure
    /// reason, when the run settles in another state it cannot leave on its own; only a run still in progress waits out
    /// <see cref="WaitTimeout"/>.</summary>
    public Task WaitForRunStateAsync(long runId, RunState state) =>
        WaitUntilAsync(() => _runs.Any(r => r.Id == runId && r.State == state), () =>
        {
            var latest = _runs.LastOrDefault(r => r.Id == runId);
            return latest is not null && latest.State != state && Settled.Contains(latest.State)
                ? $"Run {runId} ended {latest.State}, expected {state}." +
                    (string.IsNullOrEmpty(latest.FailureReason) ? "" : $" Failure reason: {latest.FailureReason}")
                : null;
        });

    private Task WaitUntilAsync(Func<bool> condition, Func<string?>? deadEnd = null)
    {
        deadEnd ??= () => null;
        lock (_lock)
        {
            if (condition()) return Task.CompletedTask;
            if (deadEnd() is { } reason) return Task.FromException(new InvalidOperationException(reason));
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((condition, signal, deadEnd));
            return signal.Task.WaitAsync(WaitTimeout);
        }
    }
}

/// <summary>Delegating store that can be told to throw, to exercise scheduler error paths.</summary>
public class FlakyRunStore(IRunStore inner) : IRunStore, IRuleSnapshotStore, IArtifactPolicyStore
{
    public void ReplaceInner(IRunStore replacement) => inner = replacement;
    private IArtifactPolicyStore Artifacts => inner as IArtifactPolicyStore
        ?? throw new InvalidOperationException("The wrapped store does not support artifact policies.");
    public Task<ArtifactPolicyCapture?> GetArtifactPolicyAsync(long runId) => Artifacts.GetArtifactPolicyAsync(runId);
    public Task<ArtifactPolicyCapture> CaptureArtifactPolicyAsync(long runId, ArtifactPolicySnapshot candidate) =>
        Artifacts.CaptureArtifactPolicyAsync(runId, candidate);
    private IRuleSnapshotStore RuleSnapshots => inner as IRuleSnapshotStore
        ?? throw new InvalidOperationException("The wrapped store does not support repository rule snapshots.");

    public Task<RuleSnapshot?> GetRuleSnapshotAsync(long runId) => RuleSnapshots.GetRuleSnapshotAsync(runId);
    public Task<RuleSnapshot> CaptureRuleSnapshotAsync(long runId, RuleSnapshot candidate) =>
        RuleSnapshots.CaptureRuleSnapshotAsync(runId, candidate);

    private int _listFailures;
    private int _appendFailures;
    public void FailListRunsTimes(int count) => _listFailures = count;
    /// <summary>The next <paramref name="count"/> AppendOutputAsync calls throw.</summary>
    public void FailAppendOutputTimes(int count) => _appendFailures = count;
    public RunState? FailSetStateTo { get; set; }
    public bool FailListFeedback { get; set; }
    public bool FailAddFeedback { get; set; }

    /// <summary>When set, AddFeedbackAsync signals FeedbackEntered and waits for this task before writing.</summary>
    public Task? HoldAddFeedback { get; set; }
    public TaskCompletionSource FeedbackEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<Run> AddRunAsync(string source, string title, PbiSnapshot snapshot, string? repo = null, string? repoPath = null, long? proceedsFrom = null, string agentBackend = AgentBackends.ClaudeCode, string hostingProvider = GitHosting.AzureDevOps, string? githubRepository = null) => inner.AddRunAsync(source, title, snapshot, repo, repoPath, proceedsFrom, agentBackend, hostingProvider, githubRepository);
    /// <summary>When set, the first GetRunAsync after a task was marked Running throws once.</summary>
    public bool FailGetRunAfterTaskRunning { get; set; }
    private bool _taskRunning;

    public Task<Run?> GetRunAsync(long id)
    {
        if (FailGetRunAfterTaskRunning && _taskRunning)
        {
            _taskRunning = false;
            throw new InvalidOperationException("cannot read run");
        }
        return inner.GetRunAsync(id);
    }

    public Task<IReadOnlyList<Run>> ListRunsAsync()
    {
        if (Interlocked.Decrement(ref _listFailures) >= 0) throw new InvalidOperationException("database is busy");
        return inner.ListRunsAsync();
    }

    public Task<Run?> SetRunHeldAsync(long id, bool isHeld) => inner.SetRunHeldAsync(id, isHeld);

    public Task<Run> SetRunStateAsync(long id, RunState state, string? failureReason = null)
    {
        if (state == FailSetStateTo) throw new InvalidOperationException("cannot write state");
        return inner.SetRunStateAsync(id, state, failureReason);
    }

    public Task<Run> PauseRunAsync(long id, DateTimeOffset resumeAt) => inner.PauseRunAsync(id, resumeAt);
    public Task<IReadOnlyList<RunPause>> ListPausesAsync(long runId) => inner.ListPausesAsync(runId);
    public Task AddInterventionAsync(long runId, string kind, string? note = null) => inner.AddInterventionAsync(runId, kind, note);
    public Task<IReadOnlyList<Intervention>> ListInterventionsAsync(long runId) => inner.ListInterventionsAsync(runId);

    /// <summary>The stage of every execution added, by id; AppendOutputAsync throws for the stage in FailAppendForStage.</summary>
    private readonly Dictionary<long, string> _stages = [];
    public string? FailAppendForStage { get; set; }
    public string? FailAppendTextPrefix { get; set; }

    public async Task<AgentExecution> AddExecutionAsync(long runId, string stage, string role, string model, int attempt = 1, int? task = null)
    {
        var execution = await inner.AddExecutionAsync(runId, stage, role, model, attempt, task);
        lock (_stages) _stages[execution.Id] = stage;
        return execution;
    }
    private readonly HashSet<long> _finishFailed = [];
    /// <summary>While set, the first FinishExecutionAsync call for each execution throws; later calls for it pass.</summary>
    public bool FailFirstFinishOfEachExecution { get; set; }

    public Task<AgentExecution> FinishExecutionAsync(long executionId, ExecutionState state, int inputTokens, int outputTokens, string? error,
        ExecutionUsage? usage = null)
    {
        if (FailFirstFinishOfEachExecution)
            lock (_finishFailed)
                if (_finishFailed.Add(executionId)) throw new InvalidOperationException("cannot finish execution");
        return inner.FinishExecutionAsync(executionId, state, inputTokens, outputTokens, error, usage);
    }
    public Task<OutputEvent> AppendOutputAsync(long executionId, string kind, string text)
    {
        if (Interlocked.Decrement(ref _appendFailures) >= 0) throw new InvalidOperationException("cannot append output");
        lock (_stages)
            if (FailAppendForStage is { } stage && _stages.TryGetValue(executionId, out var s) && s == stage
                && (FailAppendTextPrefix is null || text.StartsWith(FailAppendTextPrefix, StringComparison.Ordinal)))
                throw new InvalidOperationException("cannot append output");
        return inner.AppendOutputAsync(executionId, kind, text);
    }

    public Task<IReadOnlyList<AgentExecution>> ListExecutionsAsync(long runId) => inner.ListExecutionsAsync(runId);
    public Task<IReadOnlyList<OutputEvent>> ListOutputAsync(long executionId) => inner.ListOutputAsync(executionId);
    public Task<Run> SetRunWorkspaceAsync(long id, string branch, string worktreePath, string? baseCommit = null) => inner.SetRunWorkspaceAsync(id, branch, worktreePath, baseCommit);
    public Task<Run> SetRunCommitAsync(long id, string commitSha, IReadOnlyList<string> changedFiles) => inner.SetRunCommitAsync(id, commitSha, changedFiles);
    public Task<Run> ClearRunWorktreeAsync(long id) => inner.ClearRunWorktreeAsync(id);
    public Task<Run> SetRunPullRequestAsync(long id, long pullRequestId, string pullRequestUrl) => inner.SetRunPullRequestAsync(id, pullRequestId, pullRequestUrl);

    public virtual async Task AddFeedbackAsync(long runId, string step, AttemptFeedback feedback, int? task = null)
    {
        if (FailAddFeedback) throw new InvalidOperationException("cannot add feedback");
        if (HoldAddFeedback is { } hold)
        {
            FeedbackEntered.TrySetResult();
            await hold;
        }
        await inner.AddFeedbackAsync(runId, step, feedback, task);
    }

    public Task<IReadOnlyList<(string Step, AttemptFeedback Feedback)>> ListFeedbackAsync(long runId, string? step = null, int? task = null)
    {
        if (FailListFeedback) throw new InvalidOperationException("cannot list feedback");
        return inner.ListFeedbackAsync(runId, step, task);
    }

    public Task<IReadOnlyList<StoredFeedback>> ListStoredFeedbackAsync(long runId) => inner.ListStoredFeedbackAsync(runId);

    public Task<long> AddReviewAsync(long runId, Review review) => inner.AddReviewAsync(runId, review);
    public Task AddReviewDecisionAsync(long runId, ReviewDecision decision) => inner.AddReviewDecisionAsync(runId, decision);
    public Task<IReadOnlyList<ReviewDecision>> ListReviewDecisionsAsync(long runId) => inner.ListReviewDecisionsAsync(runId);
    public Task RecordEmptyLegacyReviewRoundAsync(long runId, int round) => inner.RecordEmptyLegacyReviewRoundAsync(runId, round);
    public Task<IReadOnlyList<LegacyReviewRoundEvidence>> ListLegacyReviewRoundEvidenceAsync(long runId) => inner.ListLegacyReviewRoundEvidenceAsync(runId);
    public Task<PlanTask> SetTaskExplanationAsync(long runId, int number, string explanation) => inner.SetTaskExplanationAsync(runId, number, explanation);
    public Task<IReadOnlyList<Review>> ListReviewsAsync(long runId) => inner.ListReviewsAsync(runId);
    public Task ReplaceVerifyResultsAsync(long runId, IReadOnlyList<VerifyResult> results) => inner.ReplaceVerifyResultsAsync(runId, results);
    public Task<IReadOnlyList<VerifyResult>> ListVerifyResultsAsync(long runId) => inner.ListVerifyResultsAsync(runId);
    public bool FailAddSpecification { get; set; }

    public Task AddSpecificationAsync(long runId, Specification specification) =>
        FailAddSpecification ? throw new InvalidOperationException("cannot add specification") : inner.AddSpecificationAsync(runId, specification);
    public Task<Specification?> GetSpecificationAsync(long runId) => inner.GetSpecificationAsync(runId);
    public Task<IReadOnlyList<PlanTask>> AddTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) => inner.AddTasksAsync(runId, plan, drafts);
    public Task<IReadOnlyList<PlanTask>> ReplacePendingTasksAsync(long runId, int plan, IReadOnlyList<TaskDraft> drafts) => inner.ReplacePendingTasksAsync(runId, plan, drafts);
    public Task<IReadOnlyList<PlanTask>> ReplaceTasksAsync(long runId, int plan, IReadOnlyList<int> replaceNumbers, IReadOnlyList<TaskDraft> drafts) => inner.ReplaceTasksAsync(runId, plan, replaceNumbers, drafts);
    public Task<IReadOnlyList<PlanTask>> ListTasksAsync(long runId) => inner.ListTasksAsync(runId);
    public Task<Run> UnblockTasksAsync(long runId, string? note)
    {
        if (FailSetStateTo == RunState.Queued) throw new InvalidOperationException("cannot write state");
        return inner.UnblockTasksAsync(runId, note);
    }
    public Task<IReadOnlyList<RunUnblock>> ListUnblocksAsync(long runId) => inner.ListUnblocksAsync(runId);
    public Task<PlanTask> SetTaskStateAsync(long runId, int number, TaskState state)
    {
        if (state == TaskState.Running) _taskRunning = true;
        return inner.SetTaskStateAsync(runId, number, state);
    }
    public Task<PlanTask> SetTaskDoneAsync(long runId, int number, string commitSha, IReadOnlyList<string> changedFiles, int? linesAdded = null, int? linesRemoved = null) => inner.SetTaskDoneAsync(runId, number, commitSha, changedFiles, linesAdded, linesRemoved);
    public Task AddReplanAsync(long runId, Replan replan) => inner.AddReplanAsync(runId, replan);
    /// <summary>When set, ListReplansAsync runs this first with the run's id; what it throws, the call throws.</summary>
    public Func<long, Task>? BeforeListReplans { get; set; }

    public async Task<IReadOnlyList<Replan>> ListReplansAsync(long runId)
    {
        if (BeforeListReplans is { } before) await before(runId);
        return await inner.ListReplansAsync(runId);
    }

    public Task<int> FailInterruptedRunsAsync(string reason) => inner.FailInterruptedRunsAsync(reason);
    public Task<PrOutcome?> GetPrOutcomeAsync(long runId) => inner.GetPrOutcomeAsync(runId);
    public Task UpsertPrOutcomeAsync(PrOutcome outcome) => inner.UpsertPrOutcomeAsync(outcome);
    public Task<IReadOnlyList<PrOutcome>> ListPrOutcomesAsync() => inner.ListPrOutcomesAsync();
}
