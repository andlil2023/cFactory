namespace CFactory.Core;

/// <summary>
/// Rejects an attempt that left the worktree unchanged: clean, or exactly as the rejected attempt before it left it.
/// The rejection is final: an agent that found nothing to change and is told to try again tends to invent a change.
/// </summary>
public sealed class NoChangesCheck(IWorkspaceProvider workspaces, IRunStore store, bool allowSatisfaction = false) : IAttemptCheck
{
    public const string Summary = "The agent finished without changing any file.";
    public const string UnchangedSummary = "The agent finished without changing any file since the previous attempt.";

    public bool Final => true;

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services,
        CancellationToken ct)
    {
        context.SatisfactionProposal = null;
        context.VerifiedSatisfaction = null;
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to check.");
        var changed = await workspaces.ChangedFilesAsync(workspace, ct);
        context.PassChangedFiles = changed.ToArray();
        if (changed.Count > 0)
        {
            // Files a rejected attempt left behind keep the worktree dirty: only its content shows this attempt did nothing.
            var tree = await workspaces.SnapshotAsync(workspace, ct);
            var last = context.LastAttemptTree;
            context.LastAttemptTree = tree is null ? null : (context.TaskNumber, attempt.Number, tree);
            // A verify repair is checked again under its attempt's number: it is never compared with that attempt.
            var unchanged = tree is not null && last is { } earlier && earlier.Task == context.TaskNumber
                && earlier.Attempt < attempt.Number && earlier.Tree == tree;
            if (unchanged && context.FixRound is null && context.TaskNumber is { } currentTask &&
                !attempt.Output.Any(o => o.Kind == "error"))
            {
                var feedback = (await store.ListFeedbackAsync(context.Run.Id, "implement", currentTask)).Select(f => f.Feedback).ToArray();
                // Only a handoff correction may reuse the exact previously checked dirty tree. Clean work,
                // unknown snapshots and ordinary code/review rejections retain normal no-change behavior.
                if (feedback.LastOrDefault() is { Source: ReviewCheck.HandoffSource, Reason: ReviewCheck.HandoffReason } lastFeedback
                    && lastFeedback.Attempt == last!.Value.Attempt
                    && TaskReviewHandoff.Resolve(currentTask, feedback, await store.ListReviewsAsync(context.Run.Id))?.Review is not null)
                    return null;
            }
            return unchanged
                ? AttemptFeedback.Create(attempt.Number, "implement", "no-changes", UnchangedSummary, Details(attempt.Output), changed)
                : null;
        }
        // A fix task may find the findings wrong: the agent's explanation is kept and the panel judges again.
        if (context.FixRound is not null && context.TaskNumber is { } task)
        {
            await store.SetTaskExplanationAsync(context.Run.Id, task, Details(attempt.Output));
            return null;
        }
        if (context.FixRound is null && attempt.Output.Any(o => o.Kind == "error"))
            return AttemptFeedback.Create(attempt.Number, "already-satisfied", "tool-failure",
                "A clean task reported a tool or provider error; its satisfaction cannot be established.", Details(attempt.Output), []);
        if (allowSatisfaction && context.FixRound is null && context.TaskNumber is { } ordinaryTask &&
            context.Scope is { } scope && context.Specification is { } specification &&
            !string.IsNullOrWhiteSpace(context.Run.CommitSha ?? workspace.BaseCommit) && workspaces is IWorkspaceCandidateValidator candidate &&
            store is IAlreadySatisfiedStore && !attempt.Output.Any(o => o.Kind == "error"))
        {
            var ids = scope.Task.Criteria.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var validIds = ids.Length > 0 && ids.All(id => specification.Criteria.Any(c =>
                c.Check != CriterionCheck.Manual && c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)));
            var prior = await store.ListFeedbackAsync(context.Run.Id, "implement", ordinaryTask);
            // Operator retry can replace a failed task with a new number. Never lose an unresolved ordinary review
            // merely because feedback is task-scoped; without an authoritative resolution this path fails closed.
            var reviews = await store.ListReviewsAsync(context.Run.Id);
            var outstanding = reviews.Where(r => r.Task is not null && r.Round is null && r.Reviewer is null)
                .GroupBy(r => r.Task).Any(g => !g.MaxBy(r => r.ExecutionId)!.Approved);
            if (validIds && prior.Count == 0 && !outstanding &&
                AlreadySatisfiedClaim.Parse(attempt.FinalText, ids, review: false) is { } claim)
            {
                await candidate.ValidateCandidateAsync(workspace, context.Run.CommitSha ?? workspace.BaseCommit, ct);
                if (AlreadySatisfiedClaim.SourcesExist(workspace.Path, claim))
                {
                    context.SatisfactionProposal = claim;
                    await services.WriteAsync("system", "No-change claim received; required verification and independent review remain outstanding.");
                    return null;
                }
            }
        }
        return AttemptFeedback.Create(attempt.Number, "implement", "no-changes", Summary, Details(attempt.Output), []);
    }

    /// <summary>What the agent said and which tools failed: the attempt's text and error lines, as "kind: text".</summary>
    private static string Details(IReadOnlyList<AgentOutput> output) =>
        string.Join("\n", output.Where(o => o.Kind is "text" or "error").Select(o => $"{o.Kind}: {o.Text}"));
}
