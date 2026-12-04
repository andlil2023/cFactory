namespace CFactory.Core;

/// <summary>
/// Rejects an attempt that left the worktree unchanged: clean, or exactly as the rejected attempt before it left it.
/// The rejection is final: an agent that found nothing to change and is told to try again tends to invent a change.
/// </summary>
public sealed class NoChangesCheck(IWorkspaceProvider workspaces, IRunStore store) : IAttemptCheck
{
    public const string Summary = "The agent finished without changing any file.";
    public const string UnchangedSummary = "The agent finished without changing any file since the previous attempt.";

    public bool Final => true;

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services,
        CancellationToken ct)
    {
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
            if (unchanged && context.FixRound is null && context.TaskNumber is { } currentTask)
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
        return AttemptFeedback.Create(attempt.Number, "implement", "no-changes", Summary, Details(attempt.Output), []);
    }

    /// <summary>What the agent said and which tools failed: the attempt's text and error lines, as "kind: text".</summary>
    private static string Details(IReadOnlyList<AgentOutput> output) =>
        string.Join("\n", output.Where(o => o.Kind is "text" or "error").Select(o => $"{o.Kind}: {o.Text}"));
}
