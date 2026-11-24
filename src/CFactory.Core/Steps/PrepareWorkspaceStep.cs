namespace CFactory.Core;

/// <summary>Creates the run's worktree on branch cfactory/run-&lt;id&gt; from the repository's base branch.</summary>
public sealed class PrepareWorkspaceStep(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot) : IFactoryStep
{
    public string Name => "prepare-workspace";

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        var run = context.Run;
        if (run.Repo is null || !config.TryGetRepo(run.Repo, out _, out var repo))
            return StepResult.Fail($"Repository '{run.Repo}' is no longer configured.");

        var branch = $"cfactory/run-{run.Id}";
        var path = Path.Combine(worktreeRoot, $"run-{run.Id}");
        var repoPath = string.IsNullOrEmpty(run.RepoPath) ? repo.Path : run.RepoPath;
        Workspace workspace;
        try
        {
            workspace = await workspaces.CreateAsync(repoPath, repo.BaseBranch, path, branch, ct);
        }
        catch (WorkspaceException ex)
        {
            return StepResult.Fail(ex.Message);
        }

        await store.SetRunWorkspaceAsync(run.Id, workspace.Branch, workspace.Path);
        context.Workspace = workspace;
        context.WorkingDirectory = workspace.Path;
        await write("system", $"Worktree {workspace.Path} on branch {workspace.Branch} from {repo.BaseBranch}");
        return StepResult.Ok;
    }
}
