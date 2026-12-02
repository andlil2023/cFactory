using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>A routing decision, distinct from a review verdict.</summary>
public sealed record ReviewerRoutingDecision(string Name, bool Selected, string Reason);

/// <summary>One final-panel round's routing snapshot, stored as JSON in factory execution output.</summary>
public sealed record ReviewerRoutingRound(int Round, IReadOnlyList<ReviewerRoutingDecision> Decisions)
{
    public const string Stage = "review-routing";
    public const string OutputKind = "review-routing";

    public static bool IsRoutingExecution(AgentExecution execution) =>
        execution.Stage == Stage && execution.Role == "factory";

    /// <summary>Only a succeeded factory execution commits a snapshot. Ignore drafts from failed or interrupted writes.</summary>
    public static ReviewerRoutingRound? ReadCommitted(AgentExecution execution, IReadOnlyList<OutputEvent> output)
    {
        if (!IsRoutingExecution(execution) || execution.State != ExecutionState.Succeeded) return null;
        var payload = output.Single(o => o.Kind == OutputKind);
        return JsonSerializer.Deserialize<ReviewerRoutingRound>(payload.Text)
            ?? throw new InvalidOperationException($"Missing routing snapshot for execution {execution.Id}.");
    }

    public static async Task<IReadOnlyList<ReviewerRoutingRound>> ListCommittedAsync(IRunStore store, long runId) =>
        await ListCommittedAsync(store, await store.ListExecutionsAsync(runId));

    internal static async Task<IReadOnlyList<ReviewerRoutingRound>> ListCommittedAsync(IRunStore store, IReadOnlyList<AgentExecution> executions)
    {
        var rounds = new List<ReviewerRoutingRound>();
        foreach (var execution in executions.Where(e => IsRoutingExecution(e) && e.State == ExecutionState.Succeeded))
            rounds.Add(ReadCommitted(execution, await store.ListOutputAsync(execution.Id))!);
        return rounds;
    }
}

/// <summary>Deterministic changed-file policy. Call with the repository's enabled reviewers in config order.</summary>
public static class ReviewerRouting
{
    private static readonly string[] Docs = ["**/*.md", "**/*.txt", "**/*.rst"];
    private static readonly string[] Ui = ["**/*.xaml", "**/*.razor", "**/*.cshtml", "**/*.css", "**/*.html", "**/*.tsx", "**/*.jsx", "**/Views/**", "**/Components/**"];
    private static readonly string[] Security = ["**/*Auth*", "**/*Security*", "**/*Secret*", "**/*Credential*", "**/*Token*", "**/*Api*/**", "**/*Process*", "**/*Command*", "**/*.json", "**/*.config", "**/*.yml", "**/*.yaml", "**/*.ps1"];
    // Explicit known types: source, UI, configuration and documentation. Unknown types trigger security.
    private static readonly HashSet<string> SourceExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".cs", ".fs", ".vb", ".js", ".mjs", ".cjs", ".jsx", ".ts", ".tsx", ".razor", ".java", ".kt", ".go", ".rs", ".py", ".c", ".h", ".cpp", ".hpp", ".swift", ".rb", ".php", ".sh", ".ps1" };
    private static readonly HashSet<string> OtherKnownExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".md", ".txt", ".rst", ".xaml", ".razor", ".cshtml", ".css", ".html", ".json", ".config", ".yml", ".yaml", ".xml", ".csproj", ".fsproj", ".sln", ".slnx", ".props", ".targets" };

    public static IReadOnlyList<ReviewerRoutingDecision> Select(
        IReadOnlyList<ReviewerConfig> reviewers, IReadOnlyList<string>? changedFiles, Specification? specification,
        bool hasCriteria = true) => Select(reviewers, changedFiles, specification, hasCriteria, null);

    internal static IReadOnlyList<ReviewerRoutingDecision> Select(
        IReadOnlyList<ReviewerConfig> reviewers, IReadOnlyList<string>? changedFiles, Specification? specification,
        bool hasCriteria, IReadOnlyDictionary<string, int>? previouslySelected)
    {
        var decisions = new List<ReviewerRoutingDecision>();
        foreach (var reviewer in reviewers.Where(r => r.Enabled))
        {
            var name = reviewer.Name;
            if (name.Equals(Reviewers.Acceptance, StringComparison.OrdinalIgnoreCase) && !hasCriteria)
            {
                decisions.Add(new(name, false, "Acceptance is ineligible without criteria."));
                continue;
            }
            if (changedFiles is null || changedFiles.Count == 0)
            {
                decisions.Add(new(name, true, "Changed files unavailable or empty; selecting conservatively."));
                continue;
            }
            string? reason = null;
            if (reviewer.Paths is null && (name.Equals("acceptance", StringComparison.OrdinalIgnoreCase) || !IsSpecialist(name)))
                reason = "Always selected by default.";
            else
                foreach (var file in changedFiles)
                {
                    var match = Match(reviewer, file);
                    if (match is null) continue;
                    reason = $"Changed file '{file}' matches {match}.";
                    break;
                }
            if (reason is null && Mentions(specification, name))
                reason = "Mentioned in specification summary or criterion text.";
            if (reason is null && previouslySelected is not null && previouslySelected.TryGetValue(name, out var earlierRound))
                reason = $"Retained from round {earlierRound} despite no current path or specification match.";
            decisions.Add(new(name, reason is not null, reason ?? "No changed file or specification text matched."));
        }
        return decisions;
    }

    private static bool IsSpecialist(string name) =>
        new[] { "code-quality", "test-coverage", "edge-cases", "ui", "security" }.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static string? Match(ReviewerConfig reviewer, string file)
    {
        if (reviewer.Paths is { } paths) return FirstPattern(paths, file);
        var name = reviewer.Name.ToLowerInvariant();
        var doc = FirstPattern(Docs, file) is not null;
        var extension = Path.GetExtension(file);
        var source = SourceExtensions.Contains(extension);
        var normalized = file.Replace('\\', '/');
        var basename = Path.GetFileNameWithoutExtension(normalized);
        var test = normalized.Split('/').Any(s => s.Equals("test", StringComparison.OrdinalIgnoreCase) || s.Equals("tests", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".Tests", StringComparison.OrdinalIgnoreCase))
            || Regex.IsMatch(basename, @"(?:^|[._-])tests?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || Regex.IsMatch(basename, @"(?<=[a-zA-Z0-9])Tests?$", RegexOptions.CultureInvariant)
            || (extension.Equals(".py", StringComparison.OrdinalIgnoreCase) && basename.StartsWith("test_", StringComparison.OrdinalIgnoreCase))
            || (basename.EndsWith(".spec", StringComparison.OrdinalIgnoreCase)
                && extension.ToLowerInvariant() is ".js" or ".mjs" or ".cjs" or ".jsx" or ".ts" or ".tsx");
        return name switch
        {
            "code-quality" when !doc => "non-documentation",
            "test-coverage" when !doc && (source || test) => test ? "test file" : "source file",
            "edge-cases" when !doc && source && !test => "non-test source file",
            "ui" => FirstPattern(Ui, file),
            "security" => SecurityMatch(file) ?? (!source && !OtherKnownExtensions.Contains(extension) ? "unknown file type" : null),
            _ => null,
        };
    }

    private static string? SecurityMatch(string file)
    {
        var direct = FirstPattern(Security, file);
        if (direct is not null) return direct;
        var parts = file.Replace('\\', '/').Split('/');
        for (var i = 1; i < parts.Length; i++)
        {
            var directory = string.Join('/', parts.Take(i));
            var match = FirstPattern(Security.Take(5).Concat(Security.Skip(6).Take(2)), directory);
            if (match is not null) return match;
        }
        return null;
    }

    private static string? FirstPattern(IEnumerable<string> patterns, string file) =>
        patterns.FirstOrDefault(pattern => RuleGlob.IsMatch(pattern, file)) is { } pattern ? $"pattern '{pattern}'" : null;

    private static bool Mentions(Specification? spec, string name)
    {
        if (spec is null || string.IsNullOrEmpty(name)) return false;
        var pattern = @"(?<![\p{L}\p{N}_-])" + Regex.Escape(name) + @"(?![\p{L}\p{N}_-])";
        return new[] { spec.Summary }.Concat(spec.Criteria.Select(c => c.Text))
            .Any(text => Regex.IsMatch(text ?? "", pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }
}
