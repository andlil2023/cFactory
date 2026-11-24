namespace CFactory.Core;

/// <summary>
/// A run without a repository only summarises; a repository run loads the rules, prepares a worktree, implements and
/// commits.
/// The implement step's checks are NoChangesCheck, then one VerifyCommandCheck per verify command of the repository.
/// </summary>
public sealed class PipelineSelector(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot, ICommandRunner commands, RulesLocation rules) : IPipelineSelector
{
    public IReadOnlyList<IStep> For(Run run)
    {
        if (run.Repo is null) return [new SummariseStep()];

        // A repository no longer configured gets no verify commands: PrepareWorkspaceStep fails such a run.
        IReadOnlyList<VerifyCommand> verify = config.TryGetRepo(run.Repo, out _, out var repo) ? [.. repo.Verify] : [];
        // NoChangesCheck comes first: it also verifies the worktree before anything is executed in it.
        IReadOnlyList<IAttemptCheck> checks =
            [new NoChangesCheck(workspaces), .. verify.Select(v => new VerifyCommandCheck(v, commands))];
        return
        [
            // First: a rule file that cannot be used fails the run before any worktree exists.
            new LoadRulesStep(rules),
            new PrepareWorkspaceStep(store, workspaces, config, worktreeRoot),
            new ImplementStep(checks, verify),
            new CommitStep(store, workspaces),
        ];
    }
}
