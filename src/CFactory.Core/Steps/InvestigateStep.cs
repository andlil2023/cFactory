namespace CFactory.Core;

/// <summary>
/// A read-only investigator restates the PBI as a specification before the implement step. The factory reads the
/// result from the agent's final message, decides the outcome itself and stores the specification. When at least one
/// gap is blocking the run ends as NeedsClarification and its worktree is removed (the branch is kept), as
/// cfactory clean does. The tasks of the result are stored as plan 1, for either outcome.
/// </summary>
public sealed class InvestigateStep(IRunStore store, IWorkspaceProvider workspaces, IReadOnlyList<VerifyCommand> verify,
    int maxTasks, IReadOnlyList<ExternalDependency>? dependencies = null, IReadOnlyList<string>? narrowedChecks = null,
    int maxAcceptanceCriteria = 6) : IJudgedAgentStep, ISkippableStep, IPreparesJudgedPrompt
{
    /// <summary>A run that resumes after a usage limit and already has its specification is not investigated again.</summary>
    public Task<bool> ShouldRunAsync(RunContext context, CancellationToken ct) => Task.FromResult(context.Specification is null);

    // One step instance per run (PipelineSelector builds the pipeline for each run): counts this run's unreadable results.
    private int _unreadable;
    private DeliveryEvidence? _delivery;
    internal DeliveryPrerequisites? Prerequisites { get; init; }

    internal async Task<DeliveryEvidence?> CheckDeliveryAsync(RunContext context, CancellationToken ct) =>
        _delivery = Prerequisites is null ? null : await Prerequisites.CheckAsync(context, ct);

    public string Name => "investigate";
    public string Role => "investigate";
    public ToolProfile Tools => ToolProfile.WorktreeRead;
    public string Unreadable => "investigation produced no result";

    public string BuildPrompt(RunContext context) => PreparePrompt(context).Text;

    PreparedPrompt IPreparesJudgedPrompt.PreparePrompt(RunContext context) => PreparePrompt(context);

    private PreparedPrompt PreparePrompt(RunContext context)
    {
        var rules = context.Run.Repo is { } repo ? context.Rules.ForInvestigate(repo, []) : [];
        return new PreparedPrompt(InvestigationPrompt.Build(context.Run, verify, maxTasks, maxAcceptanceCriteria, dependencies, narrowedChecks, rules, _delivery?.Text),
            new PromptPolicy(rules));
    }

    public async Task<StepResult?> JudgeAsync(RunContext context, long executionId, string? finalText,
        Func<string, string, Task> write, CancellationToken ct)
    {
        var result = InvestigationResult.Parse(finalText, hasVerifyCommands: verify.Count > 0, maxTasks, context.Run.Title,
            [.. dependencies?.Select(d => d.Name) ?? []], maxAcceptanceCriteria, out var planRejection, _delivery?.Gaps);
        if (result is null)
        {
            // Only the first unreadable result is followed by another investigation.
            var first = Interlocked.Increment(ref _unreadable) == 1;
            if (planRejection is not null)
                await write("system", $"investigation: task plan not valid: {planRejection}");
            if (first)
                await write("system", "investigation: result unreadable, running the investigation once more");
            return null;
        }

        foreach (var criterion in result.Criteria)
            await write("system", $"criterion {criterion.Id} [{Lower(criterion.Check)}]: {criterion.Text}");
        foreach (var gap in result.Gaps)
        {
            var about = gap.Criterion is null ? "" : $" {gap.Criterion}";
            await write("system", $"gap [{Lower(gap.Severity)}]{about}: {gap.Problem}");
        }
        // Only a plan of more than one task gets task lines: a small PBI's investigation reads exactly as before.
        for (var i = 0; result.Tasks.Count > 1 && i < result.Tasks.Count; i++)
        {
            var task = result.Tasks[i];
            var criteria = task.Criteria.Count == 0 ? "no criteria" : string.Join(", ", task.Criteria);
            await write("system", $"task {i + 1}: {task.Title} ({criteria})");
        }

        var specification = result.ToSpecification(executionId);
        await store.AddSpecificationAsync(context.Run.Id, specification);
        context.Specification = specification;
        await store.AddTasksAsync(context.Run.Id, 1, result.Tasks);

        if (!result.NeedsClarification)
        {
            var notes = result.Gaps.Count(g => g.Severity == GapSeverity.Note);
            await write("system", $"investigation: clear ({Count(result.Criteria.Count, "criterion", "criteria")}, {Count(notes, "note", "notes")})");
            return StepResult.Ok;
        }

        var blocking = result.BlockingCount;
        await write("system", $"investigation: needs clarification ({Count(blocking, "blocking gap", "blocking gaps")})");
        await RemoveWorktreeAsync(context, write, ct);
        return StepResult.Clarify(blocking == 1
            ? "Needs clarification: 1 blocking gap."
            : $"Needs clarification: {blocking} blocking gaps.");
    }

    /// <summary>"1 note", "0 notes", "2 notes".</summary>
    private static string Count(int count, string one, string many) => $"{count} {(count == 1 ? one : many)}";

    /// <summary>
    /// Removes the worktree and clears it on the run; the branch is kept. A removal that fails leaves the worktree and
    /// says how to remove it later: the run still needs clarification.
    /// </summary>
    private async Task RemoveWorktreeAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        if (context.Workspace is not { } workspace) return;
        try
        {
            await workspaces.RemoveAsync(workspace.RepoPath, workspace.Path, workspace.Branch, ct);
        }
        catch (WorkspaceException ex)
        {
            await write("system", $"Worktree could not be removed: {ex.Message}. Remove it later with: cfactory clean {context.Run.Id}");
            return;
        }
        await store.ClearRunWorktreeAsync(context.Run.Id);
    }

    private static string Lower<T>(T value) where T : Enum => value.ToString().ToLowerInvariant();
}
