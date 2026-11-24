namespace CFactory.Core;

/// <summary>
/// Reads the rules folder at the start of a repository run. A rule file that cannot be used fails the run: it is never
/// skipped. Otherwise the rules go to the context and every rule that applies to the run's repository is listed.
/// </summary>
public sealed class LoadRulesStep(RulesLocation location) : IFactoryStep
{
    public string Name => "load-rules";

    public async Task<StepResult> ExecuteAsync(RunContext context, Func<string, string, Task> write, CancellationToken ct)
    {
        var rules = RuleSet.Load(location);
        if (rules.Problems.Count > 0)
            return StepResult.Fail($"{rules.Problems.Count} rule file(s) cannot be used: " +
                string.Join("; ", rules.Problems.Select(p => $"{p.File}: {p.Reason}")));

        context.Rules = rules;
        var repo = context.Run.Repo ?? "";
        var applying = rules.Rules.Where(r => r.AppliesTo(repo)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        if (applying.Count == 0) await write("system", $"no rules apply to {repo}");
        foreach (var rule in applying)
            await write("system", $"rule {rule.Id} ({RulePrompt.Lower(rule.Kind)}, {RulePrompt.Lower(rule.Severity)})");
        return StepResult.Ok;
    }
}
