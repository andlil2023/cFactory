namespace CFactory.Core;

/// <summary>
/// After the last task: one read-only review of the whole branch against the whole PBI. It runs for every run whose
/// specification has at least one criterion, also a one-task run; otherwise it is skipped and leaves no execution. The factory decides the outcome
/// from the verdict; a rejected verdict fails the run, and the commits and the worktree stay. An unreadable verdict gets
/// one more review (the judged-step path); a second one fails the run.
/// </summary>
public sealed class FinalReviewStep(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify)
    : IJudgedAgentStep, ISkippableStep
{
    public const string StepName = "final-review";

    // One step instance per run: what ShouldRunAsync gathered, for the prompt and the judgement.
    private IReadOnlyList<Rule> _rules = [];
    private string _prompt = "";
    private IReadOnlyList<string> _replanMet = [];
    private int _unreadable;

    public string Name => StepName;
    public string Role => "review";
    public ToolProfile Tools => ToolProfile.WorktreeRead;
    public string Unreadable => "final review produced no verdict";

    public async Task<bool> ShouldRunAsync(RunContext context, CancellationToken ct)
    {
        var run = context.Run;
        var tasks = await store.ListTasksAsync(run.Id);
        var replans = await store.ListReplansAsync(run.Id);
        if (context.Specification is not { Criteria.Count: > 0 }) return false;

        var workspace = context.Workspace ?? throw new InvalidOperationException("The run has no workspace to review.");
        var repo = run.Repo ?? throw new InvalidOperationException("The run has no repository to review.");

        var changed = (await workspaces.ChangedFilesAsync(workspace, ct))
            .Concat(tasks.SelectMany(t => t.ChangedFiles ?? []))
            .Distinct(StringComparer.Ordinal).ToList();
        var diff = await workspaces.DiffFromBaseAsync(workspace, ct);
        _rules = context.Rules.ForReview(repo, changed);
        _replanMet = replans.SelectMany(r => r.Met).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        _prompt = FinalReviewPrompt.Build(run, _rules, verify, diff, context.Specification, tasks, _replanMet);
        return true;
    }

    public string BuildPrompt(RunContext context) => _prompt;

    public IReadOnlyList<string> Notes(RunContext context) => [RulePrompt.Note(_rules)];

    public async Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
        Func<string, string, Task> write, CancellationToken ct)
    {
        var ids = context.Specification?.Criteria.Select(c => c.Id).ToList() ?? [];
        var verdict = FinalReviewVerdict.Parse(finalText, ids, _rules);
        if (verdict is null)
        {
            if (Interlocked.Increment(ref _unreadable) == 1)
                await write("system", "final-review: verdict unreadable, running the review once more");
            return null;
        }

        await store.AddReviewAsync(context.Run.Id, new Review(_unreadable + 1, executionId, verdict.Approved, verdict.Summary,
            [.. _rules.Select(r => r.Id)], verdict.Findings, Criteria: verdict.Criteria));

        foreach (var criterion in verdict.Criteria.Where(c => !c.Met))
        {
            if (_replanMet.Contains(criterion.Id, StringComparer.OrdinalIgnoreCase))
                await write("system",
                    $"final-review: criterion {criterion.Id} reported met by the re-plan is not met: {criterion.Reason}");
        }

        var blocking = verdict.MustCount;
        var advisory = verdict.Findings.Count - blocking;
        await write("system", $"final-review: {(verdict.Approved ? "approved" : "rejected")} ({blocking} blocking, {advisory} advisory)");
        return verdict.Approved
            ? StepResult.Ok
            : StepResult.FailWith($"final review rejected: {verdict.UnmetCount} criteria not met, {blocking} must findings");
    }
}
