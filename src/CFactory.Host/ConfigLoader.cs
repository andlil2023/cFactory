using System.Text.Json;
using CFactory.Core;

namespace CFactory.Host;

public sealed class ConfigInvalidException(string path, string reason)
    : Exception($"Config file is invalid: {path}: {reason}");

public static class ConfigLoader
{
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
        if (string.IsNullOrWhiteSpace(config.ClaudePath)) return "claudePath must not be empty.";
        if (config.Models is null) return "models must not be null.";
        foreach (var (role, model) in config.Models)
            if (string.IsNullOrWhiteSpace(model)) return $"models.{role} must not be empty.";
        if (config.Repos is null) return "repos must not be null.";
        foreach (var (name, repo) in config.Repos)
        {
            if (string.IsNullOrWhiteSpace(name)) return "repos must not contain an empty repository name.";
            if (repo is null) return $"repos.{name} must not be null.";
            if (string.IsNullOrWhiteSpace(repo.Path) || !Path.IsPathFullyQualified(repo.Path))
                return $"repos.{name}.path must be an absolute path.";
            if (string.IsNullOrWhiteSpace(repo.BaseBranch)) return $"repos.{name}.baseBranch must not be empty.";
        }
        return null;
    }
}
