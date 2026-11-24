namespace CFactory.Core;

/// <summary>Rejects an attempt that left the worktree unchanged.</summary>
public sealed class NoChangesCheck(IWorkspaceProvider workspaces) : IAttemptCheck
{
    public const string Summary = "The agent finished without changing any file.";

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, int attempt, CancellationToken ct)
    {
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to check.");
        var changed = await workspaces.ChangedFilesAsync(workspace, ct);
        return changed.Count > 0
            ? null
            : AttemptFeedback.Create(attempt, "implement", "no-changes", Summary, "", []);
    }
}
