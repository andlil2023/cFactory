namespace CFactory.Core;

/// <summary>
/// One reviewer of the review panel in one round: a read-only agent run with the reviewer's own model. The factory decides
/// pass or fail from the verdict (no Must finding; for acceptance also every non-dismissed criterion met) and stores it as
/// a review. The step always returns Ok: the panel reads pass or fail from the store.
/// </summary>
internal sealed class ReviewerStep(IRunStore store, ReviewerConfig reviewer, string model, int round, string prompt,
    IReadOnlyList<Rule> rules, IReadOnlySet<string> dismissedCriteria, IReadOnlyList<string>? replanMet = null,
    IReadOnlyList<Review>? history = null) : IJudgedAgentStep, IPreparesJudgedPrompt
{
    private int _unreadable;
    internal FinalVerificationInvocation? FinalPass { get; init; }

    public string Name => $"review:{reviewer.Name}#{round}";
    public string Role => "review";
    public ToolProfile Tools => ToolProfile.WorktreeRead;
    public string? Model => model;
    public string Unreadable => $"reviewer {reviewer.Name} produced no verdict";

    public string BuildPrompt(RunContext context) => prompt;

    public PreparedPrompt PreparePrompt(RunContext context) =>
        new(BuildPrompt(context), new PromptPolicy(rules, reviewer.Name, round));

    public IReadOnlyList<string> Notes(RunContext context) => [RulePrompt.Note(rules)];

    public async Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
        Func<string, string, Task> write, CancellationToken ct)
    {
        string summary;
        IReadOnlyList<ReviewFinding> findings;
        IReadOnlyList<CriterionResult>? criteria = null;
        bool passed;

        if (string.Equals(reviewer.Name, Reviewers.Acceptance, StringComparison.OrdinalIgnoreCase))
        {
            var ids = context.Specification?.Criteria.Select(c => c.Id).ToList() ?? [];
            var verdict = FinalReviewVerdict.Parse(finalText, ids, rules);
            if (verdict is null) return await UnreadableAsync(write);
            (summary, findings, criteria, passed) = (verdict.Summary, verdict.Findings, verdict.Criteria,
                verdict.ApprovedIgnoring(dismissedCriteria));
            foreach (var c in criteria.Where(c => !c.Met
                && (replanMet ?? []).Contains(c.Id, StringComparer.OrdinalIgnoreCase)))
                await write("system", $"{Name}: criterion {c.Id} reported met by the re-plan is not met: {c.Reason}");
        }
        else
        {
            var verdict = PanelVerdict.Parse(finalText, rules);
            if (verdict is null) return await UnreadableAsync(write);
            (summary, findings, passed) = (verdict.Summary, verdict.Findings, verdict.Passed);
        }

        var storedFindings = history is null ? findings : ReviewFindingHistory.Annotate(findings, history);
        await store.AddReviewAsync(context.Run.Id, new Review(_unreadable + 1, executionId, passed, summary,
            [.. rules.Select(r => r.Id)], storedFindings, Task: null, Criteria: criteria)
        {
            Reviewer = reviewer.Name,
            Round = round,
            Model = model,
            Status = passed ? ReviewStatus.Pass : ReviewStatus.Fail,
        });

        var blocking = findings.Count(f => f.Severity == RuleSeverity.Must);
        var advisory = findings.Count - blocking;
        await write("system", $"{Name}: {(passed ? "pass" : "fail")} ({blocking} blocking, {advisory} advisory)");
        return StepResult.Ok;
    }

    private async Task<StepResult?> UnreadableAsync(Func<string, string, Task> write)
    {
        if (Interlocked.Increment(ref _unreadable) == 1)
            await write("system", $"{Name}: verdict unreadable, running the review once more");
        return null;
    }
}
