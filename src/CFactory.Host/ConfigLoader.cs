using System.Text.Json;
using System.Text.RegularExpressions;
using CFactory.Core;

namespace CFactory.Host;

public sealed class ConfigInvalidException(string path, string reason)
    : Exception($"Config file is invalid: {path}: {reason}");

public static class ConfigLoader
{
    /// <summary>A verify command's name appears in output lines and feedback: plain ASCII, no spaces.</summary>
    private static readonly Regex VerifyName = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant);

    public static string ConfigPath(string stateDirectory) => Path.Combine(stateDirectory, "config.json");

    /// <summary>Loads and validates config.json. A missing file gives the defaults.</summary>
    public static FactoryConfig Load(string stateDirectory)
    {
        var path = ConfigPath(stateDirectory);
        FactoryConfig config;
        try
        {
            config = FactoryConfig.Load(path);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new ConfigInvalidException(path, ex.Message);
        }

        var problem = Validate(config);
        if (problem is not null) throw new ConfigInvalidException(path, problem);
        return config;
    }

    // JSON null can slip past the non-nullable property types, so check them explicitly.
    private static string? Validate(FactoryConfig config)
    {
        if (config.ApiPort is < 1 or > 65535) return "apiPort must be between 1 and 65535.";
        if (config.DashboardPort is < 1 or > 65535) return "dashboardPort must be between 1 and 65535.";
        if (config.MaxActiveRuns < 1) return "maxActiveRuns must be at least 1.";
        if (config.MaxAttempts < 1) return "maxAttempts must be at least 1.";
        if (config.MaxVerifyRepairs < 0) return "maxVerifyRepairs must be at least 0.";
        if (config.MaxNewTasksPerReplan < 0) return "maxNewTasksPerReplan must be at least 0.";
        if (config.MaxReplacedTasksPerRun < 0) return "maxReplacedTasksPerRun must be at least 0.";
        if (config.PrSyncMinutes < 0) return "prSyncMinutes must be at least 0.";
        if (config.AgentBackend == AgentBackends.Pi)
        {
            if (ValidatePi(config.Pi) is { } piProblem) return piProblem;
        }
        else if (config.AgentBackend == AgentBackends.ClaudeCode)
        {
            if (string.IsNullOrWhiteSpace(config.ClaudePath)) return "claudePath must not be empty.";
            if (config.Models is null) return "models must not be null.";
            foreach (var (role, model) in config.Models)
                if (string.IsNullOrWhiteSpace(model)) return $"models.{role} must not be empty.";
        }
        else return "agentBackend must be \"claude-code\" or \"pi\".";
        if (!string.IsNullOrEmpty(config.RulesPath) && !Path.IsPathFullyQualified(config.RulesPath))
            return "rulesPath must be an absolute path.";
        if (!string.IsNullOrEmpty(config.BenchPath) && !Path.IsPathFullyQualified(config.BenchPath))
            return "benchPath must be an absolute path.";
        if (!GitHosting.IsKnown(config.HostingProvider))
            return "hostingProvider must be \"azure-devops\" or \"github\".";
        if (config.Repos is null) return "repos must not be null.";
        foreach (var (name, repo) in config.Repos)
        {
            if (string.IsNullOrWhiteSpace(name)) return "repos must not contain an empty repository name.";
            if (repo is null) return $"repos.{name} must not be null.";
            if (string.IsNullOrWhiteSpace(repo.Path) || !Path.IsPathFullyQualified(repo.Path))
                return $"repos.{name}.path must be an absolute path.";
            if (string.IsNullOrWhiteSpace(repo.BaseBranch)) return $"repos.{name}.baseBranch must not be empty.";
            if (!GitHosting.IsKnown(config.HostingFor(repo)))
                return $"repos.{name}.hostingProvider must be \"azure-devops\" or \"github\".";
            if (config.HostingFor(repo) == GitHosting.GitHub && GitHubRepository.Parse(repo.GitHubRepository) is null)
                return $"repos.{name}.githubRepository must be a GitHub owner/repository.";
            if (repo.GitHubDeliveries is { } deliveries && (config.HostingFor(repo) != GitHosting.GitHub ||
                !GitHubDelivery.Valid(deliveries, GitHubRepository.Parse(repo.GitHubRepository))))
                return $"repos.{name}.githubDeliveries must map unique same-repository issue URLs to either delivery pullRequests or tracker requiredIssues (1-12 distinct positive numbers, no self-links, nested trackers or numbers used as both issue and PR).";
            if (config.AgentBackend == AgentBackends.Pi)
            {
                if (repo.PiModels is null) return $"repos.{name}.piModels must not be null.";
                foreach (var (role, id) in repo.PiModels)
                {
                    if (role is not ("implement" or "investigate" or "review" or FactoryConfig.ImplementEscalationKey))
                        return $"repos.{name}.piModels contains an unknown repository role: '{role}'.";
                    if (!PiModelId.IsMatch(id ?? "") && !config.Pi!.LocalProviders.Any(p => p.QualifiedId == id))
                        return $"repos.{name}.piModels.{role} must be an OpenAI model ID or a configured local provider/model.";
                }
            }
            if (repo.PiQuickChecks is null || repo.PiQuickChecks.Count > 32 || repo.PiQuickChecks.Any(p => p.Value is null || !PiQuickChecks.Valid(p.Key, p.Value)))
                return $"repos.{name}.piQuickChecks must contain at most 32 named build, filtered test or changed-tests checks with relative .csproj paths.";
            if (repo.PiQuickCheckMaxCalls < 1) return $"repos.{name}.piQuickCheckMaxCalls must be at least 1.";
            if (ValidateVerify(name, repo.Verify) is { } problem) return problem;
            if (repo.CaptureTaskTestResults && (repo.TestImpact is not null || !repo.Verify.Any(VerifyCommandCheck.ObservesCases)))
                return $"repos.{name}.captureTaskTestResults requires a compatible dotnet test command without testImpact.";
            if (repo.TestImpact is { } pilot)
            {
                try { pilot.Validate(repo.Verify); }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException)
                { return $"repos.{name}.testImpact: {ex.Message}"; }
                if (!repo.Review) return $"repos.{name}.testImpact requires normal task review.";
            }
            if (ValidateDependencies(name, repo.ExternalDependencies) is { } depProblem) return depProblem;
            if (repo.ArtifactGeneration is { Enabled: true } artifacts && ValidateArtifacts(name, artifacts) is { } artifactProblem)
                return artifactProblem;
        }
        return ValidateReviewers(config);
    }

    private static readonly Regex ArtifactAlias = new(@"\A[a-zA-Z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ArtifactProjectPath = new(@"\A(?:[A-Za-z0-9_][A-Za-z0-9_. -]*/)*[A-Za-z0-9_][A-Za-z0-9_. -]*\.csproj\z", RegexOptions.CultureInvariant);
    private static string? ValidateArtifacts(string repo, ArtifactGenerationConfig config)
    {
        var at = $"repos.{repo}.artifactGeneration";
        foreach (var (name, value) in new (string, long)[] {
            ("maxCallsPerAttempt", config.MaxCallsPerAttempt), ("timeoutSeconds", config.TimeoutSeconds),
            ("maxFiles", config.MaxFiles), ("maxFileBytes", config.MaxFileBytes),
            ("maxGenerationBytes", config.MaxGenerationBytes), ("maxRunBytes", config.MaxRunBytes) })
            if (value <= 0) return $"{at}.{name} must be positive.";
        if (config.MaxFileBytes > config.MaxGenerationBytes)
            return $"{at}.maxFileBytes must not exceed maxGenerationBytes.";
        if (config.MaxGenerationBytes > config.MaxRunBytes)
            return $"{at}.maxGenerationBytes must not exceed maxRunBytes.";
        if (config.Projects is null || config.Projects.Count == 0) return $"{at}.projects must not be empty.";
        foreach (var (alias, project) in config.Projects)
        {
            var setting = $"{at}.projects.{alias}";
            if (!ArtifactAlias.IsMatch(alias)) return $"{setting} has an invalid alias.";
            if (project is null) return $"{setting} must not be null.";
            if (project.Project is not { Length: > 0 and <= 256 } path || !ArtifactProjectPath.IsMatch(path)
                || !ArtifactPathPolicy.IsValidPath(path))
                return $"{setting}.project must be a safe relative .csproj path.";
            if (project.BaselineInputs is { } inputs && inputs.Any(p => !ArtifactPathPolicy.IsValidPath(p, allowGlobs: true)))
                return $"{setting}.baselineInputs must contain safe relative patterns.";
        }
        foreach (var (name, list) in new[] { ("allowedExtensions", config.AllowedExtensions), ("allowedDestinations", config.AllowedDestinations), ("protectedPaths", config.ProtectedPaths) })
        {
            if (list is null || list.Count == 0 || list.Any(string.IsNullOrWhiteSpace))
                return $"{at}.{name} must be nonempty and contain no blank entries.";
            if (name == "allowedExtensions"
                ? list.Any(s => !ArtifactPathPolicy.IsSupportedSuffix(s))
                : list.Any(p => !ArtifactPathPolicy.IsValidPath(p, allowGlobs: true)))
                return $"{at}.{name} contains an invalid entry.";
        }
        return null;
    }

    private static readonly Regex PiModelId = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);

    private static string? ValidatePi(PiConfig? pi)
    {
        if (pi is null) return "pi is required when agentBackend is pi.";
        if (string.IsNullOrWhiteSpace(pi.NodePath)) return "pi.nodePath must not be empty.";
        if (pi.HeartbeatIntervalSeconds is < 1 or > int.MaxValue / 1000)
            return "pi.heartbeatIntervalSeconds must be between 1 and 2147483 seconds.";
        if (pi.ProviderSilenceWarningSeconds < 1)
            return "pi.providerSilenceWarningSeconds must be a positive whole number of seconds.";
        if (pi.InactivityTimeoutSeconds is < 0 or > 2_147_483)
            return "pi.inactivityTimeoutSeconds must be between 0 and 2147483 seconds.";
        if (!PiModelId.IsMatch(pi.DefaultModel ?? "")) return "pi.defaultModel must be an OpenAI model ID (without a provider prefix).";
        if (pi.LocalProviders is null) return "pi.localProviders must not be null.";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in pi.LocalProviders)
        {
            if (provider is null || !Regex.IsMatch(provider.Name ?? "", @"\Alocal-[A-Za-z0-9._-]{1,60}\z")
                || !names.Add(provider.Name!))
                return "pi.localProviders entries need unique names starting with local-.";
            if (!PiModelId.IsMatch(provider.Model ?? ""))
                return "pi.localProviders model must be an unqualified model ID.";
            if (!Regex.IsMatch(provider.BaseUrl ?? "", @"\Ahttp://127\.0\.0\.1:[1-9][0-9]{0,4}/v1\z")
                || !Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out _))
                return "pi.localProviders baseUrl must be http://127.0.0.1:<port>/v1.";
            if (provider.MaxTokens <= 0 || provider.ContextWindow <= provider.MaxTokens)
                return "pi.localProviders maxTokens must be positive and smaller than contextWindow.";
        }
        if (pi.Models is null) return "pi.models must not be null.";
        foreach (var (role, model) in pi.Models)
        {
            if (!FactoryConfig.AgentRoles.Contains(role) && role != "test-impact" && role != FactoryConfig.ImplementEscalationKey) return $"pi.models contains an unknown role: '{role}'.";
            if (!PiModelId.IsMatch(model ?? "")) return $"pi.models.{role} must be an OpenAI model ID.";
        }
        return null;
    }

    private static readonly Regex ReviewerName = new(@"^[a-z0-9-]+\z", RegexOptions.CultureInvariant);

    private static string? ValidateReviewers(FactoryConfig config)
    {
        if (!string.IsNullOrEmpty(config.ReviewersPath) && !Path.IsPathFullyQualified(config.ReviewersPath))
            return "reviewersPath must be an absolute path.";
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (config.Reviewers is null)
            known.Add(Reviewers.Acceptance);
        else
        {
            foreach (var reviewer in config.Reviewers)
            {
                if (reviewer is null) return "reviewers must not contain null.";
                var name = reviewer.Name ?? "";
                if (!known.Add(name)) return $"reviewers contains \"{name}\" twice.";
                if (!ReviewerName.IsMatch(name)) return $"reviewers.{name}.name must match [a-z0-9-]+.";
                if (config.AgentBackend == AgentBackends.Pi && reviewer.PiModel is { } model && !PiModelId.IsMatch(model))
                    return $"reviewers.{name}.piModel must be an OpenAI model ID.";
                if (reviewer.Mode != "manual") return $"reviewers.{name}.mode must be \"manual\".";
                if (!Reviewers.IsBuiltIn(name) && string.IsNullOrWhiteSpace(reviewer.PromptFile))
                    return $"reviewers.{name}.promptFile is required for a custom reviewer.";
            }
        }
        foreach (var (repoName, repo) in config.Repos)
        {
            if (repo.Reviewers is null) continue;
            foreach (var wanted in repo.Reviewers)
                if (wanted is null || !known.Contains(wanted))
                    return $"repos.{repoName}.reviewers names unknown reviewer \"{wanted}\".";
        }
        return null;
    }

    /// <summary>Null when the rules folder and the worktree root are apart, else the reason they must be.</summary>
    public static string? RulesWorktreeConflict(FactoryConfig config, string stateDirectory)
    {
        var rules = config.ResolveRules(stateDirectory).Path;
        var root = config.ResolveWorktreeRoot(stateDirectory);
        return IsSameOrInside(rules, root) || IsSameOrInside(root, rules)
            ? $"The rules folder '{rules}' and the worktree root '{root}' must not contain each other."
            : null;
    }

    public static bool IsSameOrInsideFolder(string path, string folder) => IsSameOrInside(path, folder);

    private static bool IsSameOrInside(string path, string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        return full.Equals(parent, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ValidateDependencies(string repo, List<ExternalDependency>? dependencies)
    {
        if (dependencies is null) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < dependencies.Count; i++)
        {
            var at = $"repos.{repo}.externalDependencies[{i}]";
            var dependency = dependencies[i];
            if (dependency is null) return $"{at} must not be null.";
            if (string.IsNullOrWhiteSpace(dependency.Name)) return $"{at}.name must not be empty.";
            if (!names.Add(dependency.Name))
                return $"repos.{repo}.externalDependencies contains '{dependency.Name}' more than once (names are compared ignoring case).";
        }
        return null;
    }

    private static string? ValidateVerify(string repo, List<VerifyCommand>? verify)
    {
        if (verify is null) return $"repos.{repo}.verify must not be null.";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < verify.Count; i++)
        {
            var at = $"repos.{repo}.verify[{i}]";
            var command = verify[i];
            if (command is null) return $"{at} must not be null.";
            if (string.IsNullOrEmpty(command.Name)) return $"{at}.name must not be empty.";
            if (!VerifyName.IsMatch(command.Name))
                return $"{at}.name must start with a letter or digit and hold only letters, digits, '.', '_' and '-'.";
            if (!names.Add(command.Name)) return $"{at}.name '{command.Name}' is used more than once.";
            if (string.IsNullOrWhiteSpace(command.Command)) return $"{at}.command must not be empty.";
            if (command.Args is null) return $"{at}.args must not be null.";
            for (var j = 0; j < command.Args.Count; j++)
                if (command.Args[j] is null) return $"{at}.args[{j}] must not be null.";
            if (command.TimeoutMinutes < 1) return $"{at}.timeoutMinutes must be at least 1.";
            if (command.Env is null) return $"{at}.env must not be null.";
            foreach (var (variable, value) in command.Env)
            {
                var where = $"repos.{repo}.verify '{command.Name}' env variable '{variable}'";
                if (string.IsNullOrEmpty(variable)) return $"repos.{repo}.verify '{command.Name}' env variable name must not be empty.";
                if (string.Equals(variable, CommandRequest.FinalTrxVariable, StringComparison.OrdinalIgnoreCase))
                    return $"{where}: reserved for final TRX capture.";
                if (variable.Contains('=')) return $"{where}: the name must not contain '='.";
                if (value is null) return $"{where}: the value must not be null.";
            }
        }
        return null;
    }
}
