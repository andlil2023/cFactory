using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

public sealed record TaskCheckObservation(string Name, bool Passed, int? ExitCode);
public sealed record TaskCaseObservation(string Scope, string Method, string Name, string Outcome, string? Project);

/// <summary>Append-only observations, never a recovered authorization. Only the owning task gate writes these.</summary>
public sealed record TaskGateObservation(long Run, int Task, int Plan, long Edit, int Attempt, int Limit,
    string? Candidate, string Phase, string? Reason, string? Diagnostic, TaskCheckObservation[] Commands,
    TaskCaseObservation[] Cases, int Omitted, int? RepairLimit = null)
{
    public const string Kind = "task-gate";
    internal static string? Identity(string? candidate) => string.IsNullOrWhiteSpace(candidate) ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(candidate)));

    internal static TaskGateObservation Capture(RunContext context, long edit, int attempt, int limit, int repairLimit,
        string? candidate, string phase, AttemptFeedback? failure)
    {
        var evidence = failure?.FailedSelection is { } failed ? context.TaskTestEvidence.Append(failed) : context.TaskTestEvidence;
        // Bound the display independently of full-suite size. Keep non-passes first;
        // the complete invocation remains in its existing evidence event.
        const int displayLimit = 40;
        var rows = evidence.SelectMany(e => e.Results.Select(r => (e.Scope, Row: r)));
        var shown = rows.Where(p => p.Row.Outcome != SelectedTestOutcome.Passed)
            .Concat(rows.Where(p => p.Row.Outcome == SelectedTestOutcome.Passed)).Take(displayLimit)
            .Select(p => new TaskCaseObservation(p.Scope, p.Row.Method, p.Row.TestName, p.Row.Outcome.ToString(), p.Row.Project)).ToArray();
        // Never publish the implementation summary, provider error, diff, command line or raw log.
        var diagnostic = failure?.Reason switch
        {
            "exit-code" when failure.FailedCases is { Count: > 0 } => "Failed cases: " + string.Join(", ", failure.FailedCases.Take(5)),
            "exit-code" => string.Join(", ", Regex.Matches(failure.Details, @"\b(?:CS|FS|BC|MSB|CA|RZ)\d{3,6}\b")
                .Select(m => m.Value).Distinct().Take(5)),
            "missing-required-result" or "check-unavailable" => failure.Summary,
            _ => null
        };
        return new(context.Run.Id, context.TaskNumber!.Value, context.Scope!.Task.Plan, edit, attempt, limit,
            Identity(candidate), phase, failure?.Reason, diagnostic,
            [.. context.VerifyResults.Select(v => new TaskCheckObservation(v.Name, v.Passed, v.ExitCode))],
            shown, evidence.Sum(e => e.Results.Count) - shown.Length, repairLimit);
    }

    public static TaskGateObservation? Read(AgentExecution owner, OutputEvent row)
    {
        if (row.Kind != Kind || row.ExecutionId != owner.Id || owner.Stage != "implement") return null;
        try
        {
            var value = JsonSerializer.Deserialize<TaskGateObservation>(row.Text);
            return value is { Commands: not null, Cases: not null, Phase: not null } && value.Run == owner.RunId &&
                value.Task == owner.Task && value.Attempt == owner.Attempt && value.Limit >= value.Attempt && value.Edit >= owner.Id &&
                value.Commands.All(c => c is not null) && value.Cases.All(c => c is not null) ? value : null;
        }
        catch (JsonException) { return null; }
    }
}

public sealed record TaskProofGoal(string Id, string? Text, string Check, string? How);
public sealed record TaskFindingGoal(string Id, string Problem, string? Fix);

/// <summary>Read-only task projection shared by the host and offline inspection. No scheduling decisions.</summary>
public sealed record TaskCompletionView(int Number, string State, string Evidence, string Review,
    TaskProofGoal[] Criteria, TaskFindingGoal[] Findings, string[] Required, string[] Actions, TaskGateObservation? Observation,
    string? PlannedObservation)
{
    public static TaskCompletionView? Project(Run run, PlanTask task, Specification? specification,
        IReadOnlyList<AgentExecution> executions, IReadOnlyList<Review> reviews, PanelRepairAssignment? panel,
        TaskGateObservation? observation, IReadOnlyList<AttemptFeedback> feedback)
    {
        var context = new RunContext(run, ".") { Scope = new(task, 1, 1, [task], null), TaskNumber = task.Number,
            Specification = specification, FixRound = task.FixRound };
        var edits = executions.Where(e => e.RunId == run.Id && e.Task == task.Number && e.Stage is "implement" or "implement-repair").ToArray();
        var edit = edits.MaxBy(e => e.Id);
        var owner = edits.Where(e => e.Stage == "implement").MaxBy(e => e.Id);
        var review = reviews.Where(r => r.Task == task.Number && r.Reviewer is null && r.Round is null).MaxBy(r => r.ExecutionId);
        // While a new edit is in progress, resolve the same authoritative rejection
        // as dispatch. A newly recorded verdict can precede its feedback row.
        var handoff = review is null || review.ExecutionId < edit?.Id
            ? TaskReviewHandoff.ForDispatch(task.Number, feedback, reviews) : null;
        if (handoff is not null) review = handoff.Review;
        var goals = TaskCompletionGoals.From(context, review, panel);
        if (goals is null) return null;
        if (observation is { } o && (o.Run != run.Id || o.Task != task.Number || o.Plan != task.Plan ||
            !edits.Any(e => e.Id == o.Edit && e.Attempt == o.Attempt))) observation = null;
        var done = task.State == TaskState.Done;
        var stale = observation is not null && (observation.Edit != edit?.Id || observation.Reason == "candidate-unavailable" ||
            owner?.State == ExecutionState.Failed && observation.Phase is "ready" or "checking" ||
            task.State is TaskState.Replaced or TaskState.Stopped || edit?.State is ExecutionState.Limited or ExecutionState.Stopped ||
            task.State == TaskState.Failed && observation.Phase == "accepted" ||
            owner?.State is ExecutionState.Limited or ExecutionState.Stopped);
        var current = stale ? null : observation;
        var approved = review is { Approved: true } && review.ExecutionId > edit?.Id && current?.Phase == "accepted" &&
            review.Attempt == current.Attempt && executions.Any(e => e.Id == review.ExecutionId && e.RunId == run.Id &&
                e.Task == task.Number && e.State == ExecutionState.Succeeded);
        var decision = task.State == TaskState.Blocked || task.State == TaskState.Failed && run.State == RunState.NeedsClarification;
        var exhausted = task.State == TaskState.Failed && current is { Phase: "exhausted" };
        var evidenceStop = task.State == TaskState.Failed && feedback.LastOrDefault() is { Routing.Stop: true } stopped &&
            stopped.Attempt == current?.Attempt && stopped.Reason == current.Reason ? stopped.Routing : null;
        var status = done ? "Task complete" : task.State == TaskState.Replaced ? "Replaced" :
            task.State == TaskState.Stopped ? "Stopped" : evidenceStop is not null ? "Verification blocked" : decision ? "External decision needed" : exhausted ? "Factory budget exhausted" :
            run.State == RunState.Paused && task.State == TaskState.Running ? "Paused" : "Work remaining";
        var evidence = stale ? "Stale" : current is null ? "Unknown" : evidenceStop is not null ? "Unproved" :
            current.Commands.Any(c => !c.Passed) || current.Reason is "missing-required-result" or "failed-test-result" ? "Failed" :
            current.Commands.Length > 0 || current.Cases.Length > 0 ? "Observed" : "Unknown";
        var findings = done || approved ? [] : goals.AssignedReview.Concat(goals.CurrentReview)
            .Select(b => new TaskFindingGoal(b.Id, b.Finding.Problem, b.Finding.Fix))
            .Concat((goals.Panel?.Findings ?? []).Select(id => task.FixRound is { } round &&
                PanelRepairRequestEvidence.FindingSource(id, reviews, round) is { } source
                    ? new TaskFindingGoal(id, source.Finding.Problem, source.Finding.Fix)
                    : new TaskFindingGoal(id, "Panel finding source unavailable", null)))
            .DistinctBy(b => b.Id).ToArray();
        var criteria = task.Criteria.Select(id => goals.Criteria.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) is { } c
            ? new TaskProofGoal(c.Id, c.Text, c.Check.ToString(), c.How) : new TaskProofGoal(id, null, "Unknown", null)).ToArray();
        string[] actions = done || task.State == TaskState.Replaced ? [] : evidenceStop is not null ?
            [$"Inspect verification scope and reporting for {evidenceStop.Obligation}. Resume only after addressing the evidence gap."] : decision ?
            [task.BlockedOn is { } name ? $"Resolve dependency: {name}. {task.BlockedReason}" : "Clarify the outstanding requirement before resuming."] :
            handoff is { Review: null } || task.FixRound is not null && panel is null
                ? ["Restore the missing or ambiguous review source before retrying."] :
            approved ? ["Task review approved; commit is not yet recorded."] :
            current?.Phase == "checking" ? ["Verification is still in progress; review has not been authorized."] :
            current?.Phase == "accepted" ? ["Task checks accepted; commit is not yet recorded."] :
            [.. goals.Remaining(current?.Reason, stale, current?.Phase == "ready")];
        return new(task.Number, status, evidence, approved ? "Approved" : review is { Approved: false } ? "Rejected" : "Not established",
            criteria, findings, goals.ExecutionRequests(), actions, observation,
            goals.PlannedEvidence is { } example ? $"{example.Criterion}: {example.Condition} → {example.Expected}" : null);
    }
}
