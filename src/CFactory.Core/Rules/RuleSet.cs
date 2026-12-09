namespace CFactory.Core;

public sealed record RulesLocation(string Path, bool Explicit);

/// <summary>File is the full path of the rule file, or of a folder that cannot be read.</summary>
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
        var files = new List<string>();
        CollectRuleFiles(location.Path, files, problems);
        foreach (var file in files)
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
        Rules.Where(r => r.Kind == RuleKind.Coding && r.Targets(RuleRole.Implement) && r.AppliesTo(repo)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();

    /// <summary>Coding and review rules that apply to the repository and touch a changed file, by id.</summary>
    public IReadOnlyList<Rule> ForReview(string repo, IReadOnlyList<string> changedFiles) =>
        Rules.Where(r => r.Targets(RuleRole.Review) && r.AppliesTo(repo) && r.MatchesAny(changedFiles)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();

    public IReadOnlyList<Rule> ForInvestigate(string repo, IReadOnlyList<string> changedFiles) => ForPlanning(RuleRole.Investigate, repo, changedFiles);
    public IReadOnlyList<Rule> ForReplan(string repo, IReadOnlyList<string> changedFiles) => ForPlanning(RuleRole.Replan, repo, changedFiles);

    private IReadOnlyList<Rule> ForPlanning(RuleRole role, string repo, IReadOnlyList<string> changedFiles) =>
        Rules.Where(r => r.Targets(role) && r.AppliesTo(repo) && r.MatchesAny(changedFiles)).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();

    /// <summary>
    /// The rule files of the folder, then of each subfolder. A folder that cannot be read is a problem and the others
    /// still load. Dot folders and linked folders (junctions, symbolic links) are not entered: a link cycle never ends.
    /// </summary>
    private static void CollectRuleFiles(string folder, List<string> files, List<RuleProblem> problems)
    {
        List<string> found;
        List<string> subfolders;
        try
        {
            var directory = new DirectoryInfo(folder);
            found = [.. directory.EnumerateFiles("*.md")
                .Where(f => !string.Equals(f.Name, "README.md", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.Combine(folder, f.Name))];
            subfolders = [.. directory.EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.') && !d.Attributes.HasFlag(FileAttributes.ReparsePoint))
                .Select(d => Path.Combine(folder, d.Name))];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add(new RuleProblem(folder, $"cannot be read: {e.Message}"));
            return;
        }

        files.AddRange(found);
        foreach (var sub in subfolders) CollectRuleFiles(sub, files, problems);
    }
}
