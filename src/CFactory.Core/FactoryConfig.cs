using System.Text.Json;

namespace CFactory.Core;

public sealed record FactoryConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    public int ApiPort { get; init; } = 5080;
    public int DashboardPort { get; init; } = 8080;
    public int MaxActiveRuns { get; init; } = 1;
    public string ClaudePath { get; init; } = "claude";
    public Dictionary<string, string> Models { get; init; } = new() { ["summarise"] = "haiku" };

    public const string HomeVariable = "CFACTORY_HOME";

    /// <summary>The factory state directory: CFACTORY_HOME when set and non-empty, else %LOCALAPPDATA%\cFactory.</summary>
    public static string DefaultDirectory
    {
        get
        {
            var home = Environment.GetEnvironmentVariable(HomeVariable);
            return !string.IsNullOrEmpty(home)
                ? home
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "cFactory");
        }
    }

    public static FactoryConfig Load(string path)
    {
        if (!File.Exists(path)) return new FactoryConfig();
        return JsonSerializer.Deserialize<FactoryConfig>(File.ReadAllText(path), JsonOptions) ?? new FactoryConfig();
    }

    public void Save(string path)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public string ModelFor(string role) =>
        Models.TryGetValue(role, out var model)
            ? model
            : throw new InvalidOperationException($"No model configured for role '{role}'.");
}
