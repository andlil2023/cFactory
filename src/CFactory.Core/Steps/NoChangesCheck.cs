namespace CFactory.Core;

/// <summary>Rejects an attempt that left the worktree unchanged.</summary>
public sealed class NoChangesCheck(IWorkspaceProvider workspaces) : IAttemptCheck
{
    public const string Summary = "The agent finished without changing any file.";

    public async Task<AttemptFeedback?> CheckAsync(RunContext context, AttemptInfo attempt,
        Func<string, string, Task> write, CancellationToken ct)
    {
        var workspace = context.Workspace
            ?? throw new InvalidOperationException("The run has no workspace to check.");
        var changed = await workspaces.ChangedFilesAsync(workspace, ct);
        return changed.Count > 0
            ? null
            : AttemptFeedback.Create(attempt.Number, "implement", "no-changes", Summary, Details(attempt.Output), []);
    }

    /// <summary>What the agent said and which tools failed: the attempt's text and error lines, as "kind: text".</summary>
    private static string Details(IReadOnlyList<AgentOutput> output) =>
        string.Join("\n", output.Where(o => o.Kind is "text" or "error").Select(o => $"{o.Kind}: {o.Text}"));
}
