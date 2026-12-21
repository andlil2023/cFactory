using System.Text.Json;

namespace CFactory.Core;

/// <summary>One task check pass. Nothing from this object is restored after reopening or carried across an edit pass.</summary>
internal sealed class TaskReadiness(RunContext context, IWorkspaceProvider workspaces,
    IReadOnlyList<IAttemptCheck> checks, AttemptInfo attempt, IAttemptServices services)
{
    private readonly TaskCompletionGoals? goals = TaskCompletionGoals.From(context);
    private readonly IAttemptCheck[] mechanical = checks.Where(IsMechanical).ToArray();
    private string? candidate;
    internal string? Candidate => candidate;
    internal bool MoreChecks => completed < mechanical.Length;
    private int completed;
    private bool ready;

    internal static bool IsMechanical(IAttemptCheck check) => check is VerifyCommandCheck or TestImpactCheck;

    internal async Task<AttemptFeedback?> BeforeCheckAsync(IAttemptCheck check, CancellationToken ct)
    {
        if (TaskCompletionGoals.ObserveCases(context) && check is VerifyCommandCheck { CanObserveCases: true, CanPrepareTestOutputs: false } &&
            !mechanical.Take(completed).OfType<VerifyCommandCheck>().Any(c => c.CanPrepareTestOutputs))
            return Feedback("check-unavailable", "A test-only command needs a configured task command that first prepares the candidate's test outputs.");
        if (IsMechanical(check) && completed == 0)
        {
            candidate = context.Workspace is { } ws ? await workspaces.VerificationCandidateAsync(ws, ct) : null;
            if (string.IsNullOrWhiteSpace(candidate)) return UnsafeCandidate("Cannot identify the candidate for task verification.");
        }
        return null;
    }

    internal async Task<AttemptFeedback?> AfterCheckAsync(IAttemptCheck check, CancellationToken ct)
    {
        if (candidate is not null && (IsMechanical(check) || check is ReviewCheck or SatisfactionCheck) && !await IsCurrentAsync(ct))
            return UnsafeCandidate("Candidate changed during task verification or review; the pass cannot authorize it.");
        if (IsMechanical(check)) completed++;
        return null;
    }

    internal async Task<(AttemptFeedback? Failure, bool Final)> RequireReadyAsync(CancellationToken ct)
    {
        if (ready) return (null, false);
        if (completed != mechanical.Length)
            return (UnsafeCandidate("Configured checks did not finish before review."), true);
        if (context.TaskTestEvidence.Any(e => e.Scope == TestImpactCheck.SelectionScope && e.Results.Count != 0) &&
            !mechanical.TakeWhile(c => c is not TestImpactCheck { UsesImpactSelection: true })
                .OfType<VerifyCommandCheck>().Any(c => c.CanPrepareTestOutputs))
            return (Feedback("check-unavailable", "Selected rows are not authoritative without a configured task command that prepares the candidate's test outputs."), true);
        if (context.Scope is { ObserveRepairResults: true } or { ObserveReviewResults: true })
        {
            // An empty impact selection can be legitimate. A configured-only repair with
            // no passing observations must not be presented as a verified test suite.
            if (context.Scope.ObserveRepairResults && context.TaskTestEvidence.Count > 0 && context.TaskTestEvidence.All(e => e.Scope != TestImpactCheck.SelectionScope) &&
                !context.TaskTestEvidence.Any(e => e.Results.Any(r => r.Outcome == SelectedTestOutcome.Passed)) &&
                goals?.HasExecutionRequests != true)
                return (Feedback("check-unavailable", "Configured repair checks reported no passing tests."), true);
            var observed = context.TaskTestEvidence.Where(e => context.Scope.ObserveRepairResults || e.Scope != TestImpactCheck.SelectionScope);
            foreach (var group in observed.SelectMany(e => e.Results).GroupBy(r => r.CodeBase))
            {
                if (group.Key is not { } dll || group.Any(r => r.Project is null || r.FixtureImage is null ||
                        r.Outcome is not (SelectedTestOutcome.Passed or SelectedTestOutcome.Skipped)))
                    throw InvalidProducer();
                var image = TaskExecutionProof.ImageHash(dll);
                if (group.Any(r => r.FixtureImage != image)) throw InvalidProducer();
            }
            static StepFailedException InvalidProducer()
            {
                const string reason = "Unattributed, ambiguous or stale task test results";
                return new("task-readiness", reason, failureKind: "tool failure") { UntrustedTestResults = true, ReportProblem = reason };
            }
        }
        if (goals?.HasExecutionRequests == true)
        {
            if (!mechanical.Any(c => c is TestImpactCheck { CanObserveCases: true } or VerifyCommandCheck { CanObserveCases: true }))
                return (Feedback("check-unavailable", "No configured task check can produce the required case or fixture results."), true);
            if (context.ReadTaskProof(goals.PlannedEvidence!, context.TaskTestEvidence.SelectMany(e => e.Results).ToArray(),
                    context.WorkingDirectory) is { } missing)
            {
                var failure = Feedback("missing-required-result", $"No passing task verification for '{missing.Obligation}'. Check its project, fixture, runner filter and exact runtime case name.")
                    with { FactoryVerification = context.VerifyResults.ToArray(), RejectedProof = missing };
                var routed = VerificationRoute.Classify(context, candidate, missing, mechanical, failure);
                return (routed, routed.Routing!.Stop);
            }
        }
        if (candidate is not null && !await IsCurrentAsync(ct))
            return (UnsafeCandidate("Candidate changed before approval review; the pass cannot authorize it."), true);
        await services.WriteAsync("task-readiness", JsonSerializer.Serialize(new
        {
            run = context.Run.Id, task = context.TaskNumber, attempt = attempt.Number,
            candidate = TaskGateObservation.Identity(candidate),
            checks = mechanical.Select(c => c is VerifyCommandCheck v ? v.Command.Name : ((TestImpactCheck)c).CommandName),
            results = context.VerifyResults,
            observedCases = context.TaskTestEvidence.Sum(e => e.Results.Count)
        }));
        ready = true;
        return (null, false);
    }

    internal void AuthorizeCommit()
    {
        if (ready && candidate is not null && context.TaskNumber is { } task)
            context.ReadyTaskCandidate = (context.Run.Id, task, candidate);
    }

    private async Task<bool> IsCurrentAsync(CancellationToken ct) => context.Workspace is { } ws &&
        await workspaces.VerificationCandidateAsync(ws, ct) == candidate;

    private AttemptFeedback Feedback(string reason, string summary)
    {
        var failure = AttemptFeedback.Create(attempt.Number, "task-readiness", reason, summary, null, context.PassChangedFiles ?? []);
        if (reason != "check-unavailable" || !TaskCompletionGoals.ObserveCases(context)) return failure;
        return VerificationRoute.Block(failure, goals?.HasExecutionRequests == true
            ? string.Join(", ", goals.ExecutionRequests()) : context.Scope?.ObserveRepairResults == true ? "repair tests" : "review tests", summary);
    }

    private AttemptFeedback UnsafeCandidate(string summary) => Feedback("candidate-unavailable", summary);
}
