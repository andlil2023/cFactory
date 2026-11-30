namespace CFactory.Core;

/// <summary>
/// The last check of the implement step: a read-only review agent judges the change against the PBI and the rules
/// that touch the changed files. The factory reads the verdict from the agent's final message only and decides the
/// outcome itself; it stores the review and rejects the attempt when a finding is blocking. An unreadable verdict gets
/// one more review; a second one fails the run without blaming the attempt.
/// </summary>
public sealed class ReviewCheck(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify) : IAttemptCheck
{
    public const string StepName = "review";
    public const string Role = "review";

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt, IAttemptServices services,
        CancellationToken ct)
    {
        var run = context.Run;
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to review.");
        var repo = run.Repo ?? throw new InvalidOperationException("The run has no repository to review.");

        var changed = await workspaces.ChangedFilesAsync(workspace, ct);
        var diff = await workspaces.DiffAsync(workspace, ct);
        var rules = context.Rules.ForReview(repo, changed);
        var history = await store.ListReviewsAsync(run.Id);
        var previous = history;
        // Inside the task loop only the reviews of the same task are of use.
        if (context.TaskNumber is { } task) previous = [.. previous.Where(r => r.Task == task)];
        var prompt = ReviewPrompt.Build(run, rules, verify, changed, diff, previous, context.Specification, context.Scope);

        var review = await ReviewAsync(services, prompt, rules, ct);
        var verdict = ReviewVerdict.Parse(review.FinalText, rules);
        if (verdict is null)
        {
            await services.WriteAsync("system", "review: verdict unreadable, running the review once more");
            review = await ReviewAsync(services, prompt, rules, ct);
            verdict = ReviewVerdict.Parse(review.FinalText, rules)
                ?? throw new StepFailedException(StepName, "review produced no verdict");
        }

        var storedFindings = previous.Count > 0 ? ReviewFindingHistory.Annotate(verdict.Findings, history) : verdict.Findings;
        await store.AddReviewAsync(run.Id, new Review(attempt.Number, review.ExecutionId, verdict.Approved, verdict.Summary,
            [.. rules.Select(r => r.Id)], storedFindings, Task: context.TaskNumber));

        var blocking = verdict.Findings.Count(f => f.Severity == RuleSeverity.Must);
        var advisory = verdict.Findings.Count - blocking;
        var outcome = verdict.Approved ? "approved" : "rejected";
        await services.WriteAsync("system", $"review: {outcome} ({blocking} blocking, {advisory} advisory)");
        return verdict.Approved ? null : ReviewFeedback.Create(attempt.Number, verdict, changed);
    }

    private static Task<CheckAgentRun> ReviewAsync(IAttemptServices services, string prompt, IReadOnlyList<Rule> rules,
        CancellationToken ct) =>
        services.RunAgentAsync(StepName, Role, ToolProfile.WorktreeRead, prompt, [RulePrompt.Note(rules)], ct);
}
