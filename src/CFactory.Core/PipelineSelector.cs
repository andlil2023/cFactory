namespace CFactory.Core;

/// <summary>
/// A run without a repository only summarises; a repository run loads the rules, prepares a worktree, investigates
/// (when the repository has investigate on and the run is not a proceed run), then runs the task loop, which implements
/// and commits each task.
/// The implement step's checks are NoChangesCheck, then one VerifyCommandCheck per verify command of the repository that
/// test-impact selection does not replace, then one TestImpactCheck for all replaced commands, then ReviewCheck when the
/// repository has review on.
/// </summary>
public sealed class PipelineSelector(IRunStore store, IWorkspaceProvider workspaces, FactoryConfig config,
    string worktreeRoot, ICommandRunner commands, RulesLocation rules, string reviewersPath = "") : IPipelineSelector
{
    public IReadOnlyList<IStep> For(Run run)
    {
        if (run.Repo is null) return [new SummariseStep()];

        // A repository no longer configured gets no verify commands and no review: PrepareWorkspaceStep fails such a run.
        var configured = config.TryGetRepo(run.Repo, out _, out var repo);
        IReadOnlyList<VerifyCommand> verify = configured ? [.. repo.Verify] : [];
        // NoChangesCheck comes first: it also verifies the worktree before anything is executed in it.
        // The review comes last: it judges only an attempt the build and the tests accepted.
        var pilot = configured ? repo.TestImpact : null;
        // A no-change completion is only eligible with ordinary independent review and the full configured suite.
        var satisfaction = configured && repo.Review && verify.Count > 0 && pilot is null;
        var checks = new List<IAttemptCheck> { new NoChangesCheck(workspaces, store, satisfaction) };
        pilot?.Validate(verify);
        var replaced = pilot is null ? [] : verify.Where(v => pilot.Replaces.Contains(v.Name)).ToArray();
        var taskVerify = verify.Where(v => !replaced.Contains(v)).ToArray();
        foreach (var command in taskVerify)
            checks.Add(new VerifyCommandCheck(command, commands));
        // The selection reads the assemblies the build commands just produced, so it runs after all of them. One check
        // covers every replaced command: a second selection would only repeat the first with its own budget.
        if (replaced.Length > 0)
            checks.Add(new TestImpactCheck(replaced[0], pilot!, workspaces, commands,
                alsoReplaces: [.. replaced.Skip(1).Select(v => v.Name)], configuredCommands: replaced));
        if (satisfaction) checks.Add(new SatisfactionCheck(workspaces, verify));
        if (configured && repo.Review) checks.Add(new ReviewCheck(store, workspaces, taskVerify));

        // First: a rule file that cannot be used fails the run before any worktree exists.
        var steps = new List<IStep> { new LoadRulesStep(rules, store as IRuleSnapshotStore, store as IArtifactPolicyStore, configured ? repo : null), new PrepareWorkspaceStep(store, workspaces, config, worktreeRoot) };
        // A proceed run implements a PBI that was already investigated.
        if (configured && repo.Investigate && run.ProceedsFrom is null)
            steps.Add(new InvestigateStep(store, workspaces, verify, config.EffectiveMaxTasks,
                repo.ExternalDependencies, pilot?.Replaces, repo.EffectiveMaxAcceptanceCriteria)
            {
                Prerequisites = new DeliveryPrerequisites(repo, config.HostingFor(repo), workspaces, commands, worktreeRoot),
            });
        var pi = config.AgentBackend == AgentBackends.Pi;
        var quickChecks = pi && configured && repo.SelfVerify && repo.PiQuickChecks.Count > 0
            ? new PiQuickChecks(repo.PiQuickChecks, workspaces, commands, repo.PiQuickCheckMaxCalls, repo.TestImpact) : null;
        steps.Add(new TaskLoopStep(
            new ImplementStep(checks, taskVerify, configured && repo.SelfVerify && !pi && pilot is null, factoryOnlyVerify: pi || pilot is not null, quickChecks: quickChecks, piImplement: pi),
            new CommitStep(store, workspaces)) { FinalVerificationCommands = commands });
        // The review panel decides at run time which reviewers run (acceptance needs a criterion).
        if (configured && repo.Review) steps.Add(new ReviewPanelStep(store, workspaces, config.ForRun(run), repo, reviewersPath));
        return steps;
    }
}
