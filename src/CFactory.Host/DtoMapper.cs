using System.Globalization;
using CFactory.Contracts;
using CFactory.Core;
using Microsoft.Data.Sqlite;

namespace CFactory.Host;

public sealed class DtoMapper
{
    /// <summary>TaskCount is the size of the current plan, TasksDone the number of done tasks; both 0 without tasks.</summary>
    public RunDto ToDto(Run run, IReadOnlyList<AgentExecution> executions, IReadOnlyList<PlanTask>? tasks = null) => new(
        run.Id, run.Source, run.Title, run.State.ToString(), run.FailureReason, run.Snapshot.Sha256,
        run.CreatedAt, run.StartedAt, run.FinishedAt,
        executions.OrderBy(e => e.Id).LastOrDefault(e => !string.IsNullOrEmpty(e.Model))?.Model,
        executions.Sum(e => e.InputTokens), executions.Sum(e => e.OutputTokens),
        run.Repo, run.Branch, run.CommitSha, run.ProceedsFrom,
        executions.Count, executions.Count(e => e.FinishedAt is not null),
        tasks is null ? 0 : TaskPlan.Current(tasks).Count,
        tasks?.Count(t => t.State == TaskState.Done) ?? 0,
        run.PullRequestId, run.PullRequestUrl, run.ResumeAt,
        !string.IsNullOrEmpty(run.WorktreePath), AgentBackend: run.AgentBackend,
        HostingProvider: run.HostingProvider, GitHubRepository: run.GitHubRepository, IsHeld: run.IsHeld)
    {
        BlockedOn = tasks is null ? [] : [.. tasks.Where(t => t.State == TaskState.Blocked && !string.IsNullOrEmpty(t.BlockedOn))
            .Select(t => t.BlockedOn!).Distinct(StringComparer.OrdinalIgnoreCase)],
    };

    public ExecutionDto ToDto(AgentExecution e) => new(
        e.Id, e.RunId, e.Stage, e.Role, e.Model, e.State.ToString(), e.StartedAt, e.FinishedAt,
        e.InputTokens, e.OutputTokens, e.Error, e.Attempt, e.Task, e.AgentBackend, e.Provider);

    /// <summary>Attempts is the highest attempt among the task's implement executions, 0 when none.</summary>
    public TaskDto ToDto(PlanTask t, IReadOnlyList<AgentExecution> executions) => new(
        t.Number, t.Plan, t.Title, t.Description, t.Criteria, t.Areas, t.State.ToString(),
        executions.Where(e => e.Stage == "implement" && e.Task == t.Number).Select(e => e.Attempt).DefaultIfEmpty(0).Max(),
        t.CommitSha, t.ChangedFiles ?? [], t.FixRound, t.AlreadySatisfied is null ? t.Explanation : null, t.BlockedOn, t.BlockedReason,
        t.AlreadySatisfied is { } satisfied ? new SatisfactionDto(satisfied.ReviewExecutionId, satisfied.Candidate,
            [.. satisfied.Proposal.Select(SatisfactionEvidence)], [.. satisfied.IndependentEvidence.Select(SatisfactionEvidence)]) : null);

    private static SatisfactionEvidenceDto SatisfactionEvidence(SatisfactionEvidence e) =>
        new(e.Criterion, e.File, e.Line, e.Observation, e.Verification, e.VerificationFile, e.VerificationLine, e.Command);

    public ReplanDto ToDto(Replan r) => new(r.Plan, r.FailedTask, r.Solvable, r.Reason, r.Met, r.At,
        r.Limits is { } limits ? new(limits.MaxNewTasksPerReplan, limits.MaxReplacedTasksPerRun) : null);

    public OutputEventDto ToDto(OutputEvent o) => new(o.ExecutionId, o.Seq, o.At, o.Kind,
        o.Kind == TaskGateObservation.Kind ? "" : o.Text);

    private static TaskCompletionDto ToDto(long run, TaskCompletionView view) =>
        new(run, view.Number, view.State, view.Evidence, view.Review,
            [.. view.Criteria.Select(c => new TaskProofDto(c.Id, c.Text, c.Check, c.How))],
            [.. view.Findings.Select(f => new TaskFindingDto(f.Id, f.Problem, f.Fix))], view.Required, view.Actions,
            view.Observation is { } o ? new(o.Edit, o.Attempt, o.Limit, o.Candidate, o.Reason, o.Diagnostic,
                [.. o.Commands.Select(c => new TaskCheckDto(c.Name, c.Passed, c.ExitCode))],
                [.. o.Cases.Select(c => new TaskCaseDto(c.Scope, c.Method, c.Name, c.Outcome, c.Project))], o.Omitted) : null, view.PlannedObservation);

    public static async Task<ExternalCompletionHistoryDto?> GetExternalCompletionAsync(IExternalCompletionStore store, long id)
    {
        var history = await store.GetExternalCompletionAsync(id);
        return history is null ? null : new(history.RunId,
            [.. history.Revisions.Select(r => new ExternalCompletionRevisionDto(r.Id, r.Reported, r.Note, r.CreatedAt))]);
    }

    public static async Task<ExternalCompletionMarkerDto?> GetExternalCompletionMarkerAsync(IExternalCompletionStore store, long id)
    {
        var marker = await store.GetExternalCompletionMarkerAsync(id);
        return marker is null ? null : new(marker.RunId, marker.LatestRevisionId, marker.Reported);
    }

    public static async Task<ExternalCompletionPageDto> ListExternalCompletionRevisionsAsync(
        IExternalCompletionStore store, ExternalCompletionPageQuery query)
    {
        const int pageSize = 32;
        var rows = await store.ListExternalCompletionRevisionsAsync(query.RunId, query.AfterRevisionId,
            query.ThroughRevisionId, pageSize + 1);
        return new([.. rows.Take(pageSize).Select(r => new ExternalCompletionRevisionHeaderDto(
            r.Id, r.Reported, r.CreatedAt, r.NoteUtf8Length))], rows.Count > pageSize ? rows[pageSize - 1].Id : null);
    }

    private static async Task<IReadOnlyList<FinalVerificationRetryDto>> VerificationRetriesAsync(
        IRunStore store, long runId, IReadOnlyList<AgentExecution> executions)
    {
        if (store is not IFinalVerificationStore history || executions.Count(e => e.Stage == "final-verification") < 2)
            return [];
        var attempts = await history.ListFinalVerificationsAsync(runId);
        var results = new List<FinalVerificationRetryDto>();
        foreach (var retry in attempts.Where(i => i.RetryOf is not null))
        {
            var first = attempts.Single(i => i.Id == retry.RetryOf);
            var execution = executions.FirstOrDefault(e => e.Id == retry.ExecutionId);
            if (execution is null) continue; // A new execution started since this snapshot.
            var original = await FinalVerificationRetry.FailedTestsAsync(store, first);
            var current = await FinalVerificationRetry.FailedTestsAsync(store, retry);
            // A retry that stopped before reaching the failed command says nothing about those tests.
            // A changed failure set is a suspicion, not proof that any individual test ran or passed.
            var repeated = retry.Outcomes.ElementAtOrDefault(first.Outcomes[^1].Position);
            var comparable = execution.State is ExecutionState.Succeeded or ExecutionState.Failed &&
                (repeated?.Outcome == FinalVerificationOutcome.Passed ||
                 (repeated?.Outcome == FinalVerificationOutcome.Failed && current.Count > 0));
            results.Add(new(first.CandidateSha, first.ExecutionId, retry.ExecutionId, execution.State.ToString(),
                original, current, comparable ? [.. original.Except(current, StringComparer.Ordinal)] : []));
        }
        return results;
    }

    /// <summary>Run, snapshot text, executions and their published output; null when the run does not exist.</summary>
    public async Task<RunDetailDto?> BuildDetailAsync(IRunStore store, long runId, bool includePolicy = true)
    {
        var run = await store.GetRunAsync(runId);
        if (run is null) return null;

        // Read verdicts once, before their prerequisites. A verdict committed during this request must not
        // appear without the execution, routing snapshot or preceding human decision that was already saved.
        var allReviews = store is IRunDetailReviewReader displayReviews
            ? await displayReviews.ListRunDetailReviewsAsync(runId)
            : (await store.ListReviewsAsync(runId)).Select(r => new RunDetailReview(r, r.At)).ToList();
        // Read send-backs before executions so their destination's committed routing can override a pending policy.
        var decisions = (await store.ListReviewDecisionsAsync(runId)).OrderBy(d => d.At).ToList();
        var executions = await store.ListExecutionsAsync(runId);
        var routingRounds = new List<ReviewRoutingRoundDto>();
        var output = new List<OutputEventDto>();
        var observations = new Dictionary<int, TaskGateObservation?>();
        foreach (var execution in executions.OrderBy(e => e.Id))
        {
            // Keep the failed execution and its error visible, but never publish its uncommitted routing plan.
            if (ReviewerRoutingRound.IsRoutingExecution(execution) && execution.State != ExecutionState.Succeeded)
                continue;
            var events = await store.ListOutputAsync(execution.Id);
            if (ReviewerRoutingRound.ReadCommitted(execution, events) is { } snapshot)
                routingRounds.Add(new ReviewRoutingRoundDto(snapshot.Round,
                    [.. snapshot.Decisions.Select(d => new ReviewerSelectionDto(d.Name, d.Selected, d.Reason))]));
            foreach (var row in events.OrderBy(o => o.Seq))
            {
                if (row.Kind == TaskGateObservation.Kind && execution.Task is int task)
                    observations[task] = TaskGateObservation.Read(execution, row);
                else output.Add(ToDto(row));
            }
        }

        var tasks = await store.ListTasksAsync(runId);
        var replans = await store.ListReplansAsync(runId);

        var storedFeedback = await store.ListStoredFeedbackAsync(runId);
        var feedback = storedFeedback
            .Select(f => new AttemptFeedbackDto(f.Step, f.Feedback.Attempt, f.Feedback.Source, f.Feedback.Reason,
                f.Feedback.Summary, f.Feedback.DisplayDetails, f.Feedback.ChangedFiles, f.Task) { Id = f.Id })
            .ToList();

        var reviews = allReviews
            .Select(row =>
            {
                var r = row.Review;
                return new ReviewDto(r.Attempt, r.ExecutionId, row.StatusUnavailable ? "unavailable" : r.Approved ? "approved" : "rejected", r.Summary, r.Rules,
                    [.. r.Findings.Select(f => new ReviewFindingDto(f.Severity.ToString().ToLowerInvariant(),
                        f.Rule, f.File, f.Line, f.Problem, f.Fix, f.Criterion, f.History, f.Origin))],
                    row.RecordedAt, r.Task, [.. r.Criteria.Select(c => new ReviewCriterionDto(c.Id, c.Met, c.Reason))])
                    { Id = r.Id > 0 ? r.Id : null, FindingsUnavailable = row.FindingsUnavailable };
            })
            .ToList();

        var specification = await store.GetSpecificationAsync(runId);
        var completion = new List<TaskCompletionDto>();
        var authoritative = allReviews.Where(r => !r.StatusUnavailable && !r.FindingsUnavailable).Select(r => r.Review).ToArray();
        foreach (var task in tasks)
        {
            var panel = task.FixRound is not null && store is IPanelRepairAssignmentReader assignments
                ? await assignments.GetPanelRepairAssignmentAsync(runId, task.Number) : null;
            if (TaskCompletionView.Project(run, task, specification, executions, authoritative, panel,
                observations.GetValueOrDefault(task.Number),
                [.. storedFeedback.Where(f => f.Step == "implement" && f.Task == task.Number).Select(f => f.Feedback)]) is { } view)
                completion.Add(ToDto(runId, view));
        }
        RecoveryCandidateDto? recovery = null;
        if (store is ITaskRecoveryStore checkpoints && store is ITaskRecoveryFinalizationStore
            && await TaskRecoveryPlan.SourceAsync(store, run) is { } source)
        {
            var checkpoint = await checkpoints.GetTaskCheckpointAsync(runId, source.Plan, source.TaskNumber, source.ExecutionId);
            var identity = new RecoverySourceDto(source.Plan, source.TaskNumber, source.ExecutionId);
            recovery = checkpoint is { FailureKind: TaskCheckpoint.HandoffKind }
                ? new(identity, CanResume: false, Handoff: new(checkpoint.Workspace.Tree, checkpoint.Workspace.Content))
                : new(identity, CanResume: checkpoint is not null);
        }

        var verdictAudits = store is IReviewVerdictStore journal ? await journal.ListVerdictAuditsAsync(runId) : [];
        var policy = includePolicy ? await BuildPolicyDetailAsync(store, run, executions) : null;
        return new RunDetailDto(ToDto(run, executions, tasks), run.Snapshot.Text,
            [.. executions.Select(e => ToDto(e) with { RequestPolicy = policy?.Executions.GetValueOrDefault(e.Id) })], output,
            run.WorktreePath, run.ChangedFiles ?? [], feedback, reviews,
            specification is null ? null : ToDto(specification, Proposal.For(run, specification).Proposal is not null),
            [.. tasks.Select(t => ToDto(t, executions))], [.. replans.Select(r => ToDto(r))],
            await BuildEvidenceAsync(store, runId, specification, allReviews, executions, routingRounds, decisions))
        {
            Unblocks = [.. (await store.ListUnblocksAsync(runId)).OrderBy(u => u.At).Select(u => new UnblockDto(u.Note, u.At))],
            Recovery = recovery,
            TaskCompletion = completion,
            FinalVerificationRetries = await VerificationRetriesAsync(store, runId, executions),
            FinalRunMisses = output.Where(o => o.Kind == "test-impact-misses").Select(o => FinalRunMisses.Read(o.Text))
                .OfType<FinalRunMissReport>().Select(r => new FinalRunMissesDto(r.Selected.Count, r.Trimmed.Count, r.Unselected.Count)).LastOrDefault(),
            CapturedPolicy = policy?.CapturedPolicy,
            VerdictAudits = [.. verdictAudits.Select(a => new VerdictAuditDto(a.TaskNumber, a.Attempt, a.ReviewExecutionId,
                a.Status, [.. a.Decisions.Select(d => new VerdictDecisionDto(d.Id, d.Original, d.OriginalSeverity,
                    d.EffectiveSeverity, d.Reason, d.Action, d.Justification))],
                a.CorrectionExecutionId, a.Error, a.CorrectionResponse))],
        };
    }

    public static async Task<RunPolicyDetailDto?> BuildPolicyDetailAsync(IRunStore store, long runId)
    {
        var run = await store.GetRunAsync(runId);
        return run is null ? null : await BuildPolicyDetailAsync(store, run, await store.ListExecutionsAsync(runId));
    }

    private static async Task<RunPolicyDetailDto> BuildPolicyDetailAsync(
        IRunStore store, Run run, IReadOnlyList<AgentExecution> executions)
    {
        // Read receipts first so a recently committed receipt can see its already committed snapshot.
        IReadOnlyList<RequestPolicyReceipt> receipts = [];
        if (store is IRequestPolicyStore journal)
        {
            try { receipts = await journal.ListRequestPoliciesAsync(run.Id); }
            catch (Exception e) when (e is InvalidDataException or SqliteException)
            {
                // Optional evidence must not break unrelated detail reads.
            }
        }

        CapturedPolicyDto? inventory = null;
        var snapshotAbsent = false;
        if (store is IRuleSnapshotStore snapshots)
        {
            try
            {
                var snapshot = await snapshots.GetRuleSnapshotAsync(run.Id);
                snapshotAbsent = snapshot is null;
                if (snapshot is not null)
                    inventory = new(snapshot.Revision, [.. snapshot.Inventory.Select(ProjectDefinition)]);
            }
            catch (Exception e) when (e is InvalidDataException or SqliteException)
            {
                // A damaged capture is unavailable, not an empty or absent capture. Execution loading still fails closed.
            }
        }

        var byExecution = receipts.ToDictionary(r => r.ExecutionId);
        return new(run.Id, inventory, executions.ToDictionary(e => e.Id, e =>
            ProjectRequestPolicy(e, byExecution.GetValueOrDefault(e.Id), inventory, snapshotAbsent && run.Repo is null)));
    }

    private static PolicyDefinitionDto ProjectDefinition(RuleDefinitionReference definition)
    {
        var id = definition.Id;
        for (var i = 0; i < id.Length; i++)
        {
            if (!char.IsSurrogate(id[i])) continue;
            if (i + 1 < id.Length && char.IsSurrogatePair(id[i], id[i + 1])) { i++; continue; }

            // JSON string transport replaces isolated surrogates. Encode code units directly,
            // not via a Unicode encoder that would replace them before producing bytes.
            var hex = string.Concat(id.Select(c => ((int)c).ToString("X4", CultureInfo.InvariantCulture)));
            return new(definition.Position, hex, definition.Revision) { IdEncoding = "utf16-hex" };
        }
        return new(definition.Position, id, definition.Revision);
    }

    private static RequestPolicyDto ProjectRequestPolicy(AgentExecution execution, RequestPolicyReceipt? receipt,
        CapturedPolicyDto? inventory, bool noRepositorySnapshot)
    {
        if (execution.Role == "factory") return new(null, "not-applicable", null, null);
        if (receipt is null) return new(null, "unknown", null, null);

        var revision = inventory is not null && receipt.PolicyRevision == inventory.Revision ? inventory.Revision : null;
        IReadOnlyList<PolicyDefinitionDto>? included = null;
        if (receipt.Prepared == true && receipt.IncludedRules is { } references)
        {
            if (inventory is not null && revision is not null && references.All(r => r.Position >= 0 &&
                    r.Position < inventory.Definitions.Count && inventory.Definitions[r.Position].Revision == r.Revision))
            {
                included = [.. references.Select(r => inventory.Definitions[r.Position])];
            }
            else if (noRepositorySnapshot && execution is { Stage: "summarise", Role: "summarise" } &&
                     receipt.PolicyRevision is null && references.Count == 0)
            {
                included = [];
            }
        }

        // The execution-keyed handoff fact is independent of whether the selection resolves to this inventory.
        var dispatch = receipt.Dispatch switch
        {
            RequestDispatchEvidence.NotDispatched => "not-dispatched",
            RequestDispatchEvidence.IntentRecorded => "intent-recorded",
            RequestDispatchEvidence.RunnerReturned => "runner-returned",
            _ => "unknown",
        };
        // Panel stages embed the configured reviewer and round. Do not trust free-text receipt attribution
        // or require a verdict (an unreadable review can have a valid request receipt).
        var validPanel = receipt is { Round: > 0, Reviewer: { } reviewer } && !string.IsNullOrWhiteSpace(reviewer)
            && !reviewer.Any(c => char.IsControl(c) || c is '/' or '\\')
            && execution is { Role: "review", Task: null }
            && execution.Stage == $"review:{reviewer}#{receipt.Round}";
        return new(receipt.Prepared, dispatch, revision, included, validPanel ? receipt.Reviewer : null,
            validPanel ? receipt.Round : null);
    }

    /// <summary>The display order for reviewers and the maxReviewRounds setting.</summary>
    public FactoryConfig? Config { get; set; }

    private const string AcceptanceName = "acceptance";

    private sealed record Entry(Review Review, string Name, int Round, string Status, bool FindingsUnavailable);

    private async Task<EvidenceDto?> BuildEvidenceAsync(IRunStore store, long runId, Specification? specification,
        IReadOnlyList<RunDetailReview> reviewRows, IReadOnlyList<AgentExecution> executions, IReadOnlyList<ReviewRoutingRoundDto> routingRounds,
        IReadOnlyList<ReviewDecision> decisions)
    {
        var allReviews = reviewRows.Select(row => row.Review).ToList();
        // Without a specification (investigate off), panel evidence can still exist, even if nobody ran.
        if (specification is null
            && routingRounds.Count == 0
            && decisions.Count == 0
            && !allReviews.Any(r => r.Reviewer is not null ||
                Review.IsLegacyFinalAcceptance(r.Task.HasValue, r.Reviewer is not null, r.Criteria.Count > 0)))
            return null;
        var order = ReviewerOrder();

        var finalReviews = reviewRows.Where(row => row.Review.Task is null && row.Review.Criteria.Count > 0).ToList();
        var finalOrderUnavailable = finalReviews.Count > 1 && finalReviews.Any(row => row.RecordedAt is null);
        var finalReview = finalOrderUnavailable ? null : finalReviews
            .OrderBy(row => row.RecordedAt).ThenBy(row => row.Review.ExecutionId).LastOrDefault()?.Review;
        var entries = new List<Entry>();
        foreach (var row in reviewRows)
        {
            var r = row.Review;
            if (r.Reviewer is not null && r.Round is { } round)
                entries.Add(new Entry(r, r.Reviewer, round, row.StatusUnavailable ? "unavailable" : r.Status switch
                {
                    ReviewStatus.Pass => "pass",
                    ReviewStatus.Error => "error",
                    ReviewStatus.Fail => "fail",
                    _ => r.Approved ? "pass" : "fail",
                }, row.FindingsUnavailable));
            else if (Review.IsLegacyFinalAcceptance(r.Task.HasValue, r.Reviewer is not null, r.Criteria.Count > 0))
                entries.Add(new Entry(r, AcceptanceName, 1, row.StatusUnavailable ? "unavailable" : r.Approved ? "pass" : "fail", row.FindingsUnavailable));
        }

        // A retry runs an errored reviewer again in the same round: its later review replaces the error.
        entries.RemoveAll(e => e.Status == "error" && entries.Any(x => x.Round == e.Round && x.Review.Id > e.Review.Id
            && string.Equals(x.Name, e.Name, StringComparison.OrdinalIgnoreCase)));

        var reviewers = new List<ReviewerResultDto>();
        foreach (var e in entries.OrderBy(x => x.Round).ThenBy(x => order.TryGetValue(x.Name, out var i) ? i : int.MaxValue)
                     .ThenBy(x => x.Review.Id))
        {
            var decision = decisions.FirstOrDefault(d => d.Round == e.Round);
            var previousDismissed = DismissedCriteria(decisions, e.Round);
            reviewers.Add(ToDto(e, decision, previousDismissed));
        }

        // A send-back's dismissals take effect immediately in a legacy destination, even if its repair
        // never reaches the panel. A committed routed destination has only real verdicts.
        var sendBacks = decisions.Where(d => d.Action == ReviewAction.SendBack && d.Dismissed.Count > 0).ToList();
        // Look for later empty legacy panels as well as evidence needed for carry-forward.
        var latestRoutingRound = routingRounds.Select(r => (int?)r.Round).Max();
        var mayHaveLaterLegacyRound = latestRoutingRound is { } routedRound
            && decisions.Any(d => d.Action == ReviewAction.SendBack && d.Round >= routedRound);
        IReadOnlyList<LegacyReviewRoundEvidence> legacyEvidence = sendBacks.Count == 0 && !mayHaveLaterLegacyRound
            ? [] : await store.ListLegacyReviewRoundEvidenceAsync(runId);
        foreach (var d in sendBacks)
        {
            var next = d.Round + 1;
            if (routingRounds.Any(r => r.Round == next)) continue;
            var legacyDestination = legacyEvidence.Any(r => r.Round == next) || entries.Any(e => e.Round == next)
                || executions.Any(e => ReviewPanelStep.IsReviewerExecution(e, next));
            // Before the destination panel exists, only a saved legacy policy supports carry-forward.
            // Neither today's config nor the source round establishes the destination policy of an older decision.
            if (!legacyDestination && d.CarryDismissalsIntoPendingRound is not true) continue;
            var dismissed = new HashSet<string>(d.Dismissed, StringComparer.OrdinalIgnoreCase);
            foreach (var e in entries.Where(x => x.Round == d.Round && x.Status is "fail" or "error")
                         .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.MaxBy(x => x.Review.Id)!))
            {
                if (e.FindingsUnavailable) continue; // Cannot establish that all blockers were dismissed.
                var blocking = BlockingRefs(e, DismissedCriteria(decisions, e.Round));
                if (blocking.Count == 0 || !blocking.All(dismissed.Contains)) continue;
                if (entries.Any(x => x.Round == next && string.Equals(x.Name, e.Name, StringComparison.OrdinalIgnoreCase))) continue;
                reviewers.Add(new ReviewerResultDto(e.Name, e.Review.Model, next, "passed-by-decision",
                    "All blocking items were dismissed.", e.Review.ExecutionId, [], []));
            }
        }
        reviewers = [.. reviewers.OrderBy(r => r.Round).ThenBy(r => order.TryGetValue(r.Name, out var i) ? i : int.MaxValue)];
        var rows = (specification?.Criteria ?? []).Select(c =>
        {
            var result = finalReview?.Criteria.FirstOrDefault(x => x.Id == c.Id);
            IReadOnlyList<CriterionEvidence> evidence = result?.Evidence ?? [];
            var status = c.Check == CriterionCheck.Manual ? "manual"
                : finalOrderUnavailable ? "unavailable"
                : result is null ? "not judged"
                : result.Met ? "met" : "not met";
            var reason = status == "unavailable" ? "Latest criterion results cannot be ordered by recorded review time." : result?.Reason ?? "";
            return new EvidenceCriterionDto(c.Id, c.Text, Word(c.Check), status, reason,
                [.. evidence.Select(e => new EvidenceEntryDto(e.File, e.Line, e.Note))]);
        }).ToList();
        var verify = (await store.ListVerifyResultsAsync(runId))
            .Select(v => new VerifyResultDto(v.Name, v.Passed, v.ExitCode, (long)v.Duration.TotalMilliseconds))
            .ToList();
        var decisionDtos = decisions.Select(x => new ReviewDecisionDto(x.Round, x.Action == ReviewAction.Accept ? "accept" : "send-back",
            x.Selected, x.Dismissed, x.Note, x.At)).ToList();
        return new EvidenceDto(rows, verify, reviewers, decisionDtos, Config?.EffectiveMaxReviewRounds ?? 3)
        {
            ReviewHistoryUnreadable = reviewRows.Any(row => row.HasUnreadableEvidence),
            RoutingRounds = [.. routingRounds.OrderBy(r => r.Round)],
            // Migration-only evidence preserves carry-forward but does not prove that a panel ran.
            LatestEmptyLegacyReviewRound = latestRoutingRound is { } latest
                ? legacyEvidence.Where(r => r.Completed && r.Round > latest).Select(r => (int?)r.Round).Max()
                : null,
        };
    }

    private Dictionary<string, int> ReviewerOrder()
    {
        var order = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (Config is null) return order;
        IEnumerable<ReviewerConfig> list = Config.Reviewers ?? [new ReviewerConfig { Name = AcceptanceName }];
        foreach (var r in list) order.TryAdd(r.Name, order.Count);
        return order;
    }

    /// <summary>Criteria dismissed by the send back that ended the round before <paramref name="round"/>: they do not block again.</summary>
    private static HashSet<string> DismissedCriteria(IReadOnlyList<ReviewDecision> decisions, int round)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var previous = decisions.FirstOrDefault(d => d.Action == ReviewAction.SendBack && d.Round == round - 1);
        foreach (var reference in previous?.Dismissed ?? [])
            if (ReviewItemRef.Parse(reference) is { Kind: ReviewItemKind.Criterion } parsed) set.Add(parsed.CriterionId!);
        return set;
    }

    /// <summary>The references of the blocking items of one reviewer result: an error, Must findings and unmet criteria.</summary>
    private static List<string> BlockingRefs(Entry e, HashSet<string> dismissedCriteria)
    {
        var refs = new List<string>();
        var review = e.Review;
        if (e.Status == "error")
        {
            refs.Add(new ReviewItemRef(review.Id, ReviewItemKind.Error, null, null).ToString());
            return refs;
        }
        if (e.Status != "fail") return refs;
        for (var i = 0; i < review.Findings.Count; i++)
            if (review.Findings[i].Severity == RuleSeverity.Must)
                refs.Add(new ReviewItemRef(review.Id, ReviewItemKind.Finding, i, null).ToString());
        foreach (var c in review.Criteria.Where(c => !c.Met && !dismissedCriteria.Contains(c.Id)))
            refs.Add(new ReviewItemRef(review.Id, ReviewItemKind.Criterion, null, c.Id).ToString());
        return refs;
    }

    private static ReviewerResultDto ToDto(Entry e, ReviewDecision? decision, HashSet<string> previousDismissed)
    {
        var review = e.Review;
        var selected = new HashSet<string>(decision?.Selected ?? [], StringComparer.OrdinalIgnoreCase);
        var dismissed = new HashSet<string>(decision?.Dismissed ?? [], StringComparer.OrdinalIgnoreCase);
        string DecisionFor(string reference) =>
            selected.Contains(reference) ? "sent-back"
            : dismissed.Contains(reference) ? (decision!.Action == ReviewAction.Accept ? "accepted-open" : "dismissed")
            : "";

        var findings = review.Findings.Select((f, i) =>
        {
            var reference = new ReviewItemRef(review.Id, ReviewItemKind.Finding, i, null).ToString();
            return new ReviewerFindingDto(reference, f.Severity.ToString().ToLowerInvariant(), f.File, f.Line, f.Problem, f.Fix,
                DecisionFor(reference), f.History);
        }).ToList();
        var unmet = review.Criteria.Where(c => !c.Met && !previousDismissed.Contains(c.Id)).ToList();
        return new ReviewerResultDto(e.Name, review.Model, e.Round, e.Status, review.Summary, review.ExecutionId, findings,
            [.. unmet.Select(c => $"{c.Id}: {c.Reason}")])
        {
            FindingsUnavailable = e.FindingsUnavailable,
            UnmetRefs = [.. unmet.Select(c => new ReviewItemRef(review.Id, ReviewItemKind.Criterion, null, c.Id).ToString())],
            ErrorRef = e.Status == "error" ? new ReviewItemRef(review.Id, ReviewItemKind.Error, null, null).ToString() : null,
        };
    }

    public ProposalDto ToDto(Proposal p) => new(p.PbiId, p.SnapshotText, p.Criteria, p.BlockingGaps);

    private static SpecificationDto ToDto(Specification s, bool hasProposal) => new(s.ExecutionId, Word(s.Outcome), s.Summary,
        [.. s.Criteria.Select(c => new CriterionDto(c.Id, c.Text, c.Source, Word(c.Check), c.How))],
        [.. s.Gaps.Select(g => new GapDto(Word(g.Severity), g.Criterion, g.Problem, g.Assumption, g.Accepted))],
        [.. s.Areas.Select(a => new AreaDto(a.Path, a.Why))],
        s.At, hasProposal);

    /// <summary>The word on the wire and in the database: lower case, a hyphen before each later capital (NeedsClarification becomes needs-clarification).</summary>
    private static string Word<T>(T value) where T : struct, Enum =>
        string.Concat(value.ToString().Select((ch, i) => i > 0 && char.IsUpper(ch) ? "-" + char.ToLowerInvariant(ch) : char.ToLowerInvariant(ch).ToString()));
}
