using CFactory.Contracts;
using CFactory.Core;

namespace CFactory.Host;

public enum RunActionKind { Ok, NotFound, Refused, Failed, Invalid }

/// <summary>What an action did. Run is the run to report on (the new run for Proceed); null for Stop.</summary>
public sealed record RunActionOutcome(RunActionKind Kind, string Message, Run? Run = null, string? PullRequestUrl = null)
{
    public bool Success => Kind == RunActionKind.Ok;

    public RunActionResultDto ToDto() => new(Success, Message, PullRequestUrl);
}

/// <summary>
/// Run actions with their refusals and messages. The API endpoints and
/// the dashboard link both call this, so they cannot drift apart.
/// </summary>
public sealed class RunActions(IRunStore store, RunScheduler scheduler, IWorkspaceProvider workspaces,
    PullRequestService pullRequests, IRunNotifier notifier, DtoMapper mapper, FactoryConfig config)
{
    public static string NotFoundMessage(long id) => $"Run #{id} not found.";

    private static RunActionOutcome NotFound(long id) => new(RunActionKind.NotFound, NotFoundMessage(id));

    internal const string ExternalCompletionUnavailable = "This store does not support external-completion reports.";

    public async Task<RunActionOutcome> SetExternalCompletionAsync(long id, ExternalCompletionRequest? request)
    {
        if (request is not { Reported: bool reported })
            return new(RunActionKind.Invalid, "Specify reported as true or false.");
        if (store is not IExternalCompletionStore reports)
            return new(RunActionKind.Failed, ExternalCompletionUnavailable);

        // The store checks current eligibility and equivalence in the same transaction as the append.
        // Unlike execution actions this does not record an intervention or send a notification.
        var result = await reports.SetExternalCompletionAsync(id, new(reported, request.Note));
        return result switch
        {
            ExternalCompletionWriteResult.Changed or ExternalCompletionWriteResult.Unchanged => new(RunActionKind.Ok,
                reported ? "Reported completed outside factory" : "Not reported"),
            ExternalCompletionWriteResult.InvalidIntent => new(RunActionKind.Invalid,
                "A note must be valid plain text and may only be supplied when reporting completion."),
            ExternalCompletionWriteResult.RunNotFound => NotFound(id),
            ExternalCompletionWriteResult.Ineligible => new(RunActionKind.Refused,
                $"Run #{id} is not a finished repository run in Failed or Stopped state."),
            _ => throw new InvalidOperationException("Unknown external-completion write result."),
        };
    }

    public async Task<RunActionOutcome> StopAsync(long id)
    {
        var run = await store.GetRunAsync(id);
        if (run is null) return NotFound(id);
        var refused = new RunActionOutcome(RunActionKind.Refused, $"Run #{id} has already finished.");
        if (run.State is not (RunState.Queued or RunState.Running or RunState.Paused or RunState.ReviewFailed or RunState.Blocked)) return refused;
        if (!await scheduler.StopAsync(id)) return refused;
        await store.AddInterventionAsync(id, "stop");
        return new(RunActionKind.Ok, $"Stopping run #{id}.");
    }

    public async Task<RunActionOutcome> SetRunHeldAsync(long id, bool isHeld)
    {
        try
        {
            var run = await scheduler.SetRunHeldAsync(id, isHeld);
            return run is null ? NotFound(id) : new(RunActionKind.Ok,
                isHeld ? $"Held run #{id}." : $"Unheld run #{id}.", run);
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    // A retry or send-back note is an operator decision for the whole run: reviewers read it from here.
    private async Task<RunActionOutcome> RecordAsync(RunActionOutcome outcome, long id, string kind, string? note = null)
    {
        if (outcome.Success) await store.AddInterventionAsync(id, kind, string.IsNullOrWhiteSpace(note) ? null : note);
        return outcome;
    }

    public async Task<RunActionOutcome> ResumeAsync(long id)
    {
        try
        {
            var run = await scheduler.ResumeAsync(id);
            return run is null ? NotFound(id) : await RecordAsync(new(RunActionKind.Ok, $"Resuming run #{id}.", run), id, "resume");
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> FixAsync(long id, FixRequest request)
    {
        try
        {
            var run = await scheduler.FixAsync(id, request.Findings ?? [], request.All, request.Note);
            return run is null ? NotFound(id) : await RecordAsync(new(RunActionKind.Ok, $"Sent run #{id} back for a fix round.", run), id, "fix", request.Note);
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> AcceptAsync(long id, string? note)
    {
        try
        {
            var run = await scheduler.AcceptAsync(id, note);
            return run is null ? NotFound(id) : await RecordAsync(new(RunActionKind.Ok, $"Accepted run #{id}.", run), id, "accept");
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> RetryAsync(long id, string? note, string? mode = null, RecoverySourceDto? source = null, string? model = null)
    {
        try
        {
            TaskRecoveryRequest? recovery = null;
            if (mode is not null || source is not null || model is not null)
            {
                if (source is null) throw new ProceedRefusedException("Explicit task recovery requires plan, task number and execution ID.");
                var choice = mode?.ToLowerInvariant() switch
                {
                    null or "clean" => TaskRecoveryMode.Clean,
                    "resume" => TaskRecoveryMode.Resume,
                    "handoff" => TaskRecoveryMode.Handoff,
                    _ => throw new ProceedRefusedException("Recovery mode must be 'resume', 'handoff' or 'clean'."),
                };
                recovery = new(choice, new(source.Plan, source.TaskNumber, source.ExecutionId), model, ExplicitMode: mode is not null);
            }
            var run = await scheduler.RetryAsync(id, note, recovery);
            return run is null ? NotFound(id) : await RecordAsync(new(RunActionKind.Ok, $"Retrying run #{id}.", run), id, "retry", note);
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> UnblockAsync(long id, string? note)
    {
        try
        {
            var run = await scheduler.UnblockAsync(id, note);
            return run is null ? NotFound(id) : await RecordAsync(new(RunActionKind.Ok, $"Unblocking run #{id}.", run), id, "unblock");
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> ProceedAsync(long id)
    {
        try
        {
            var run = await scheduler.ProceedAsync(id);
            if (run is null) return NotFound(id);
            await store.AddInterventionAsync(run.Id, "proceed");
            await store.AddInterventionAsync(id, "proceed");
            return new(RunActionKind.Ok, $"Queued run #{run.Id}: {run.Title}", run);
        }
        catch (ProceedRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
    }

    public async Task<RunActionOutcome> CleanAsync(long id)
    {
        var run = await store.GetRunAsync(id);
        if (run is null) return NotFound(id);
        if (run.State is RunState.Queued or RunState.Running)
            return new(RunActionKind.Refused, $"Run #{id} is still {run.State}.");
        if (run.State == RunState.Blocked)
            return new(RunActionKind.Refused, $"Run #{id} is blocked. Unblock or stop it before cleaning its worktree.");
        if (run.State == RunState.NeedsClarification && await TaskRecoveryPlan.SourceAsync(store, run) is not null)
            return new(RunActionKind.Refused, $"Run #{id} is waiting for task clarification. Resume it with a note before cleaning.");
        if (run.WorktreePath is null || run.RepoPath is null)
            return new(RunActionKind.Refused, $"Run #{id} has no worktree.");

        try
        {
            await workspaces.RemoveAsync(run.RepoPath, run.WorktreePath, run.Branch, CancellationToken.None);
        }
        catch (WorkspaceException ex)
        {
            return new(RunActionKind.Failed, ex.Message);
        }
        var cleaned = await store.ClearRunWorktreeAsync(id);
        await notifier.RunChangedAsync(cleaned);
        return new(RunActionKind.Ok, $"Removed worktree of run #{id}. Branch {run.Branch} was kept.", cleaned);
    }

    public async Task<RunActionOutcome> OpenPullRequestAsync(long id)
    {
        try
        {
            var run = await pullRequests.OpenAsync(id, async () =>
            {
                var detail = await mapper.BuildDetailAsync(store, id, includePolicy: false);
                return PullRequestDescription.Build(detail!, $"http://localhost:{config.DashboardPort}/runs/{id}");
            });
            if (run is null) return NotFound(id);
            await notifier.RunChangedAsync(run);
            return new(RunActionKind.Ok, $"Opened draft pull request #{run.PullRequestId} for run #{id}: {run.PullRequestUrl}",
                run, run.PullRequestUrl);
        }
        catch (PullRequestRefusedException ex)
        {
            return new(RunActionKind.Refused, ex.Message);
        }
        catch (PullRequestFailedException ex)
        {
            return new(RunActionKind.Failed, ex.Message);
        }
    }
}
