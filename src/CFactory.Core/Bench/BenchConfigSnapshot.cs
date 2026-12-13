using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CFactory.Core;

public sealed record BenchReviewerSnapshot(string Name, string Model, string? PromptFile);

/// <summary>The configuration a benchmark started with. Stored as JSON with the benchmark and never changed.</summary>
public sealed record BenchConfigSnapshot(
    IReadOnlyDictionary<string, string> Models,
    IReadOnlyList<BenchReviewerSnapshot> Reviewers,
    int MaxAttempts, int MaxTasks, int MaxReplans,
    string RulesHash, string Version, string AgentBackend = AgentBackends.ClaudeCode, string? Provider = null,
    int MaxVerifyRepairs = 0, int? MaxNewTasksPerReplan = null, int? MaxReplacedTasksPerRun = null)
{
    public const string UnknownVersion = "unknown";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

    public static BenchConfigSnapshot FromJson(string json) =>
        JsonSerializer.Deserialize<BenchConfigSnapshot>(json, JsonOptions)
        ?? throw new JsonException("The benchmark configuration is empty.");

    private static IReadOnlyList<BenchReviewerSnapshot> EffectiveReviewers(FactoryConfig config) =>
        (config.Reviewers ?? [new ReviewerConfig { Name = CFactory.Core.Reviewers.Acceptance }])
            .Where(r => r.Enabled).Select(r => new BenchReviewerSnapshot(r.Name, config.ModelFor(r), r.PromptFile)).ToList();

    public bool MatchesAgentSetup(FactoryConfig config) =>
        AgentBackend == config.AgentBackend
        && Provider == ProviderFor(config)
        && FactoryConfig.AgentRoles.All(role => Models.GetValueOrDefault(role) == config.ModelFor(role))
        && Reviewers.SequenceEqual(EffectiveReviewers(config));

    private static string? ProviderFor(FactoryConfig config) =>
        config.AgentBackend == AgentBackends.Pi ? AgentBackends.OpenAi : null;

    public static BenchConfigSnapshot Capture(FactoryConfig config, string stateDirectory, string? version = null)
    {
        var models = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var role in FactoryConfig.AgentRoles) models[role] = config.ModelFor(role);
        if (config.AgentBackend == AgentBackends.ClaudeCode)
            foreach (var (role, model) in config.Models) models[role] = model;

        var reviewers = EffectiveReviewers(config);
        var hash = HashFiles(config.ResolveRules(stateDirectory).Path, config.ResolveReviewersPath(stateDirectory),
            reviewers.Select(r => r.PromptFile).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!));
        return new BenchConfigSnapshot(models, reviewers, config.MaxAttempts, config.EffectiveMaxTasks,
            config.EffectiveMaxReplans, hash, version ?? CurrentVersion(), config.AgentBackend, ProviderFor(config),
            Math.Max(0, config.MaxVerifyRepairs), config.MaxNewTasksPerReplan, config.MaxReplacedTasksPerRun);
    }

    /// <summary>SHA-256 (hex) over the rule files and the reviewer prompt files: relative path and content, in ordinal order.</summary>
    public static string HashFiles(string rulesFolder, string reviewersFolder, IEnumerable<string> promptFiles)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string label, string path)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(label + "\n"));
            byte[] content;
            try
            {
                content = File.ReadAllBytes(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                hash.AppendData(Encoding.UTF8.GetBytes("<unreadable>\n"));
                return;
            }
            hash.AppendData(Encoding.UTF8.GetBytes(content.Length + "\n"));
            hash.AppendData(content);
        }

        var rules = new List<string>();
        CollectRuleFiles(rulesFolder, rules);
        foreach (var file in rules.Select(f => (Rel: Path.GetRelativePath(rulesFolder, f).Replace('\\', '/'), Full: f))
                     .OrderBy(f => f.Rel, StringComparer.Ordinal))
            Add("rule:" + file.Rel, file.Full);
        foreach (var prompt in promptFiles.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal))
            Add("prompt:" + prompt.Replace('\\', '/'), Path.Combine(reviewersFolder, prompt));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    // Same files as RuleSet.Load reads.
    private static void CollectRuleFiles(string folder, List<string> files)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            var directory = new DirectoryInfo(folder);
            files.AddRange(directory.EnumerateFiles("*.md")
                .Where(f => !string.Equals(f.Name, "README.md", StringComparison.OrdinalIgnoreCase))
                .Select(f => Path.Combine(folder, f.Name)));
            foreach (var sub in directory.EnumerateDirectories()
                         .Where(d => !d.Name.StartsWith('.') && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                CollectRuleFiles(Path.Combine(folder, sub.Name), files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An unreadable folder adds no files.
        }
    }

    /// <summary>The commit after '+' of an informational version; "unknown" when there is none.</summary>
    public static string ParseVersion(string? informationalVersion)
    {
        if (string.IsNullOrWhiteSpace(informationalVersion)) return UnknownVersion;
        var plus = informationalVersion.IndexOf('+');
        if (plus < 0) return UnknownVersion;
        var commit = informationalVersion[(plus + 1)..].Trim();
        return commit.Length == 0 ? UnknownVersion : commit;
    }

    public static string CurrentVersion() => ParseVersion(typeof(BenchConfigSnapshot).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
}
