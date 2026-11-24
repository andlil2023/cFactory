namespace CFactory.Core;

/// <summary>A run without a repository only summarises; a repository run prepares a worktree, implements and commits.</summary>
public sealed class PipelineSelector(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot) : IPipelineSelector
{
    public IReadOnlyList<IStep> For(Run run) => run.Repo is null
        ? [new SummariseStep()]
        :
        [
            new PrepareWorkspaceStep(store, workspaces, config, worktreeRoot),
            new ImplementStep([new NoChangesCheck(workspaces)]),
            new CommitStep(store, workspaces),
        ];
}
