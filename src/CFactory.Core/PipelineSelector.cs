namespace CFactory.Core;

/// <summary>
/// A run without a repository only summarises; a repository run loads the rules, prepares a worktree, implements and
/// commits.
/// The implement step's checks are NoChangesCheck, then one VerifyCommandCheck per verify command of the repository,
/// then ReviewCheck when the repository has review on.
/// </summary>
public sealed class PipelineSelector(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot, ICommandRunner commands, RulesLocation rules) : IPipelineSelector
{
    public IReadOnlyList<IStep> For(Run run)
    {
        if (run.Repo is null) return [new SummariseStep()];

        // A repository no longer configured gets no verify commands and no review: PrepareWorkspaceStep fails such a run.
        var configured = config.TryGetRepo(run.Repo, out _, out var repo);
        IReadOnlyList<VerifyCommand> verify = configured ? [.. repo.Verify] : [];
        // NoChangesCheck comes first: it also verifies the worktree before anything is executed in it.
        // The review comes last: it judges only an attempt the build and the tests accepted.
        var checks = new List<IAttemptCheck> { new NoChangesCheck(workspaces) };
        checks.AddRange(verify.Select(v => new VerifyCommandCheck(v, commands)));
        if (configured && repo.Review) checks.Add(new ReviewCheck(store, workspaces, verify));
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
