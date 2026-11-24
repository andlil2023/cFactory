namespace CFactory.Core;

public sealed record RulesLocation(string Path, bool Explicit);

/// <summary>File is the full path of the rule file.</summary>
public sealed record RuleProblem(string File, string Reason);

public sealed record RuleSet(IReadOnlyList<Rule> Rules, IReadOnlyList<RuleProblem> Problems)
{
    public static RuleSet Empty { get; } = new([], []);

    public static RuleSet Load(RulesLocation location)
    {
        if (!Directory.Exists(location.Path))
            return location.Explicit ? new RuleSet([], [new RuleProblem(location.Path, "rules folder not found")]) : Empty;

        var rules = new List<Rule>();
        var problems = new List<RuleProblem>();
        foreach (var file in RuleFiles(location.Path))
        {
            var id = Path.ChangeExtension(Path.GetRelativePath(location.Path, file), null).Replace('\\', '/');
            try
            {
                rules.Add(RuleParser.Parse(id, File.ReadAllText(file)));
            }
            catch (RuleFormatException e)
            {
                problems.Add(new RuleProblem(file, e.Message));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                problems.Add(new RuleProblem(file, $"cannot be read: {e.Message}"));
            }
        }
        return new RuleSet(rules, problems);
    }

    /// <summary>Coding rules that apply to the repository, by id.</summary>
    public IReadOnlyList<Rule> ForImplement(string repo) =>
        Rules.Where(r => r.Kind == RuleKind.Coding && r.AppliesTo(repo)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();

    /// <summary>Coding and review rules that apply to the repository and touch a changed file, by id.</summary>
    public IReadOnlyList<Rule> ForReview(string repo, IReadOnlyList<string> changedFiles) =>
        Rules.Where(r => r.AppliesTo(repo) && r.MatchesAny(changedFiles)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();

    private static IEnumerable<string> RuleFiles(string folder)
    {
        foreach (var file in Directory.EnumerateFiles(folder, "*.md"))
            if (!string.Equals(Path.GetFileName(file), "README.md", StringComparison.OrdinalIgnoreCase))
                yield return file;
        foreach (var sub in Directory.EnumerateDirectories(folder))
            if (!Path.GetFileName(sub).StartsWith('.'))
                foreach (var file in RuleFiles(sub))
                    yield return file;
    }
}
