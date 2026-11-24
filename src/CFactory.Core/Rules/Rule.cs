namespace CFactory.Core;

public enum RuleKind { Coding, Review }

public enum RuleSeverity { Must, Should }

/// <summary>Repos and Paths are empty when the tag is absent (every repository / whole repository).</summary>
public sealed record Rule(string Id, RuleKind Kind, RuleSeverity Severity,
    IReadOnlyList<string> Repos, IReadOnlyList<string> Paths, string Text)
{
    public bool AppliesTo(string repo) =>
        Repos.Count == 0 || Repos.Any(r => string.Equals(r, repo, StringComparison.OrdinalIgnoreCase));

    public bool MatchesAny(IReadOnlyList<string> files) =>
        Paths.Count == 0 || Paths.Any(glob => files.Any(file => RuleGlob.IsMatch(glob, file)));
}
