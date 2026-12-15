namespace CFactory.Core;

/// <summary>
/// Restores a repository run's rule inputs, or validates and commits them before any agent can use them.
/// Every rule that applies to the run's repository is listed.
/// </summary>
public sealed class LoadRulesStep(RulesLocation location, IRuleSnapshotStore? snapshots,
    IArtifactPolicyStore? artifacts, RepoConfig? repository) : IFactoryStep
{
    public string Name => "load-rules";

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        if (snapshots is null) return StepResult.Fail("The run store does not support repository rule snapshots.");

        var snapshot = await snapshots.GetRuleSnapshotAsync(context.Run.Id);
        if (snapshot is null)
        {
            ct.ThrowIfCancellationRequested();
            var loaded = RuleSet.Load(location);
            if (loaded.Problems.Count > 0)
                return StepResult.Fail($"{loaded.Problems.Count} rule file(s) cannot be used: " +
                    string.Join("; ", loaded.Problems.Select(p => $"{p.File}: {p.Reason}")));

            ct.ThrowIfCancellationRequested();
            snapshot = await snapshots.CaptureRuleSnapshotAsync(context.Run.Id, RuleSnapshot.Capture(loaded));
        }

        ct.ThrowIfCancellationRequested();
        if (repository is not null)
        {
            if (artifacts is null) return StepResult.Fail("The run store does not support repository artifact policies.");
            var capture = await artifacts.GetArtifactPolicyAsync(context.Run.Id);
            ct.ThrowIfCancellationRequested();
            if (capture is null)
                capture = await artifacts.CaptureArtifactPolicyAsync(context.Run.Id, ArtifactPolicySnapshot.Capture(repository.ArtifactGeneration));
            ct.ThrowIfCancellationRequested();
            context.CapturedArtifactPolicy = capture;
        }
        context.CapturedPolicy = snapshot;
        var rules = context.Rules = snapshot.Definitions;
        var repo = context.Run.Repo ?? "";
        var applying = rules.Rules.Where(r => r.AppliesTo(repo)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        if (applying.Count == 0) await write("system", $"no rules apply to {repo}");
        foreach (var rule in applying)
            await write("system", $"rule {rule.Id} ({RulePrompt.Lower(rule.Kind)}, {RulePrompt.Lower(rule.Severity)})");
        return StepResult.Ok;
    }
}
