namespace CFactory.Core;

/// <summary>
/// Commits everything in the worktree to the run's branch and records the commit on the run. Inside the task loop it
/// also marks the task Done with its commit, and the run gets the changed files of all its Done tasks.
/// </summary>
public sealed class CommitStep(IRunStore store, IWorkspaceProvider workspaces) : IFactoryStep
{
    /// <summary>A task title longer than this is cut in the commit subject.</summary>
    private const int MaxSubjectTitle = 120;

    public string Name => "commit";

    /// <summary>
    /// Without a scope: "cfactory run &lt;id&gt;: &lt;run title&gt;" and the source. With a scope the subject names the
    /// task by its position in the plan, and the body names the PBI and the source.
    /// </summary>
    public static string BuildMessage(Run run, TaskScope? scope) => scope is null
        ? $"cfactory run {run.Id}: {run.Title}\n\nSource: {run.Source}"
        : $"cfactory run {run.Id}, task {scope.Position} of {scope.Size}: {SubjectTitle(scope.Task.Title)}\n\n" +
          $"PBI: {run.Title}\nSource: {run.Source}";

    /// <summary>The title on one line, cut to 120 characters ending in "..." when longer.</summary>
    private static string SubjectTitle(string title)
    {
        var line = title.Replace("\r\n", " ", StringComparison.Ordinal).Replace('\r', ' ').Replace('\n', ' ');
        return line.Length <= MaxSubjectTitle ? line : line[..(MaxSubjectTitle - 3)] + "...";
    }

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to commit.");
        var run = context.Run;
        IReadOnlyList<string> files;
        string sha;
        try
        {
            var repair = context.Scope?.Task.Evidence?.FinalSuiteRepair;
            if (repair?.RequiredPassingMethods is { Count: > 0 } required)
            {
                var passed = context.TaskTestEvidence.SelectMany(e => e.Results).Where(r => r.SelectedDllPath is not null)
                    .GroupBy(r => new RepairTestMethod(r.SelectedDllPath!, r.Method))
                    .Where(g => g.All(r => r.Outcome == SelectedTestOutcome.Passed)).Select(g => g.Key).ToHashSet();
                if (required.FirstOrDefault(method => !passed.Contains(method)) is { } missing)
                    return StepResult.Fail($"No passing task verification row for '{missing.Method}' in '{missing.AssemblyPath}'.");
            }
            files = await workspaces.ChangedFilesAsync(workspace, ct);
            if (context.ReadyTaskCandidate is { } ready && (ready.Run != run.Id || ready.Task != context.TaskNumber ||
                await workspaces.VerificationCandidateAsync(workspace, ct) != ready.Candidate))
                return StepResult.Fail("The candidate changed after its task checks and review; no commit is authorized.");
            ct.ThrowIfCancellationRequested();
            if (repair is not null && (run.CommitSha != repair.SourceCandidate || files.Count == 0))
                return StepResult.Fail("Final-suite repair requires a change on the failed candidate.");
            if (context.VerifiedSatisfaction is { } satisfaction && context.FixRound is null && context.TaskNumber is { } satisfiedTask)
            {
                if (files.Count != 0 || store is not IAlreadySatisfiedStore satisfiedStore ||
                    workspaces is not IWorkspaceCandidateValidator validator ||
                    (context.Run.CommitSha ?? workspace.BaseCommit) != satisfaction.Candidate ||
                    context.VerifyResults.Count == 0 || context.VerifyResults.Any(v => !v.Passed))
                    return StepResult.Fail("Cannot safely finalize the already-satisfied task: candidate or verification is unavailable.");
                await validator.ValidateCandidateAsync(workspace, satisfaction.Candidate, ct);
                if (!AlreadySatisfiedClaim.SourcesExist(workspace.Path, satisfaction.Proposal) ||
                    !AlreadySatisfiedClaim.SourcesExist(workspace.Path, satisfaction.IndependentEvidence) ||
                    !AlreadySatisfiedClaim.VerificationExists(workspace.Path, satisfaction.Proposal, context.Specification!, context.VerifyResults) ||
                    !AlreadySatisfiedClaim.VerificationExists(workspace.Path, satisfaction.IndependentEvidence, context.Specification!, context.VerifyResults))
                    return StepResult.Fail("Cannot safely finalize the already-satisfied task: evidence is unavailable.");
                ct.ThrowIfCancellationRequested();
                await satisfiedStore.CompleteAlreadySatisfiedAsync(run.Id, satisfiedTask, satisfaction);
                await write("system", "Task independently verified as already satisfied; no commit created.");
                return StepResult.Ok;
            }
            if (context.HandoffToCommit is not null && (files.Count == 0 || repair is not null))
                return StepResult.Fail("Cannot commit the retained handoff candidate.");
            if (context.FixRound is not null && context.TaskNumber is { } fixTask && files.Count == 0)
            {
                // The fix task changed nothing: no commit; the task is Done and the panel judges the branch again.
                await store.SetTaskDoneAsync(run.Id, fixTask, run.CommitSha ?? "", [], 0, 0);
                await write("system", "Fix task changed nothing; no commit");
                return StepResult.Ok;
            }
            var message = BuildMessage(run, context.Scope);
            sha = context.HandoffToCommit is { } checkpoint
                ? await ((IWorkspaceCheckpointProvider)workspaces).CommitCheckpointAsync(workspace, checkpoint, message, ct)
                : repair is null ? await workspaces.CommitAllAsync(workspace, message, ct)
                : workspaces is IWorkspaceRepairCommitter guarded ? await guarded.CommitRepairAsync(workspace, repair.SourceCandidate, message, ct)
                : throw new WorkspaceException("Cannot commit on the expected final-suite repair parent.");
            if (repair?.SourceCandidate == sha) return StepResult.Fail("Final-suite repair did not produce a new candidate.");
        }
        catch (WorkspaceException ex)
        {
            return StepResult.Fail(ex.Message);
        }

        var runFiles = files;
        if (context.TaskNumber is { } task)
        {
            (int Added, int Removed)? lines = null;
            try
            {
                // The commit exists; a stop must not skip the bookkeeping below.
                lines = await workspaces.CountLinesAsync(workspace, sha, CancellationToken.None);
            }
            catch (Exception ex) when (ex is WorkspaceException or OperationCanceledException)
            {
                await write("system", $"Could not count the changed lines: {ex.Message}");
            }
            await store.SetTaskDoneAsync(run.Id, task, sha, files, lines?.Added, lines?.Removed);
            // The run's files are those of all its Done tasks, in the order they were first changed.
            runFiles = [.. (await store.ListTasksAsync(run.Id))
                .Where(t => t.State == TaskState.Done)
                .OrderBy(t => t.Number)
                .SelectMany(t => t.ChangedFiles ?? [])
                .Distinct()];
        }
        await store.SetRunCommitAsync(run.Id, sha, runFiles);
        await write("system", $"Committed {sha} ({files.Count} files)");
        return StepResult.Ok;
    }
}
