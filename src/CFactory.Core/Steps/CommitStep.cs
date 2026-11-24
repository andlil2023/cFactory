namespace CFactory.Core;

/// <summary>Commits everything in the worktree to the run's branch and records the commit on the run.</summary>
public sealed class CommitStep(IRunStore store, IWorkspaceProvider workspaces) : IFactoryStep
{
    public string Name => "commit";

    public static string BuildMessage(Run run) => $"cfactory run {run.Id}: {run.Title}\n\nSource: {run.Source}";

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to commit.");
        var run = context.Run;
        IReadOnlyList<string> files;
        string sha;
        try
        {
            files = await workspaces.ChangedFilesAsync(workspace, ct);
            sha = await workspaces.CommitAllAsync(workspace, BuildMessage(run), ct);
        }
        catch (WorkspaceException ex)
        {
            return StepResult.Fail(ex.Message);
        }

        await store.SetRunCommitAsync(run.Id, sha, files);
        await write("system", $"Committed {sha} ({files.Count} files)");
        return StepResult.Ok;
    }
}
