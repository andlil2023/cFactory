namespace CFactory.Core;

/// <summary>Creates the run's worktree on branch cfactory/run-&lt;id&gt; from the repository's base branch.</summary>
public sealed class PrepareWorkspaceStep(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot) : IFactoryStep, ISkippableStep
{
    public string Name => "prepare-workspace";

    /// <summary>A run that resumes after a usage limit keeps the worktree it has: the step does not run again.</summary>
    public Task<bool> ShouldRunAsync(RunContext context, CancellationToken ct) => Task.FromResult(context.Workspace is null);

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        var run = context.Run;
        if (run.Repo is null || !config.TryGetRepo(run.Repo, out _, out var repo))
            return StepResult.Fail($"Repository '{run.Repo}' is no longer configured.");

        var branch = $"cfactory/run-{run.Id}";
        var path = Path.Combine(worktreeRoot, $"run-{run.Id}");
        var repoPath = string.IsNullOrEmpty(run.RepoPath) ? repo.Path : run.RepoPath;
        var baseRef = string.IsNullOrEmpty(run.BaseCommit) ? repo.BaseBranch : run.BaseCommit;
        Workspace workspace;
        string? resolvedBase = null;
        var source = baseRef;
        try
        {
            // The run already has its worktree: it was paused by a usage limit and the factory restarted since.
            if (run.WorktreePath is not null)
                workspace = await workspaces.OpenRunWorkspaceAsync(run, repo, ct);
            else if (string.IsNullOrEmpty(run.BaseCommit) && repo.LocalOnly)
            {
                if (workspaces is not ILocalBranchWorkspaceProvider local)
                    return StepResult.Fail("The workspace provider does not support local-only branches.");
                workspace = await local.CreateFromLocalBranchAsync(repoPath, repo.BaseBranch, path, branch, ct);
                resolvedBase = workspace.BaseCommit;
                source = $"local {repo.BaseBranch} at {resolvedBase}";
            }
            else if (string.IsNullOrEmpty(run.BaseCommit) && workspaces is IFreshOriginWorkspaceProvider origin)
            {
                workspace = await origin.CreateFromOriginAsync(repoPath, repo.BaseBranch, path, branch, ct);
                resolvedBase = workspace.BaseCommit;
                source = $"origin/{repo.BaseBranch} at {resolvedBase}";
            }
            else
                workspace = await workspaces.CreateAsync(repoPath, baseRef, path, branch, ct);
        }
        catch (WorkspaceException ex)
        {
            return StepResult.Fail(ex.Message);
        }

        await store.SetRunWorkspaceAsync(run.Id, workspace.Branch, workspace.Path, resolvedBase);
        context.Workspace = workspace;
        context.WorkingDirectory = workspace.Path;
        await write("system", $"Worktree {workspace.Path} on branch {workspace.Branch} from {source}");
        return StepResult.Ok;
    }
}
