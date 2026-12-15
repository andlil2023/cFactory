using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>A canonical, immutable capture of effective lexical artifact settings.</summary>
public sealed class ArtifactPolicySnapshot
{
    public const int FormatVersion = 1;
    public int Version => FormatVersion;
    public string Payload { get; }
    public string Revision { get; }
    // Return a fresh copy so neither callers nor deserialization can mutate the capture.
    public ArtifactGenerationConfig Settings => JsonSerializer.Deserialize<ArtifactGenerationConfig>(Payload)!;

    private ArtifactPolicySnapshot(string payload)
    {
        Payload = payload;
        Revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
    }

    public static ArtifactPolicySnapshot Capture(ArtifactGenerationConfig? input)
    {
        if (input?.Enabled != true)
            return new ArtifactPolicySnapshot(JsonSerializer.Serialize(new ArtifactGenerationConfig()));
        if (input.MaxCallsPerAttempt <= 0 || input.TimeoutSeconds <= 0 || input.MaxFiles <= 0 ||
            input.MaxFileBytes <= 0 || input.MaxFileBytes > input.MaxGenerationBytes || input.MaxGenerationBytes > input.MaxRunBytes ||
            input.Projects is null || input.Projects.Count == 0)
            throw new ArgumentException("Invalid artifact policy.", nameof(input));
        static List<string> Set(List<string>? values, bool suffix, bool required)
        {
            if ((required && (values is null || values.Count == 0)) ||
                values?.Any(v => suffix ? !ArtifactPathPolicy.IsSupportedSuffix(v) : !ArtifactPathPolicy.IsValidPath(v, true)) == true)
                throw new ArgumentException("Invalid artifact policy set.");
            // RuleGlob's regex performs invariant case folding on UTF-16 code units,
            // not Unicode scalar values. In particular, surrogate pairs must not be folded.
            return (values ?? []).Select(v => suffix ? v.ToUpperInvariant() : new string(v.Select(char.ToLowerInvariant).ToArray())).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        }
        var projects = new Dictionary<string, ArtifactProject>(StringComparer.Ordinal);
        foreach (var (alias, project) in input.Projects.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (!Regex.IsMatch(alias, @"\A[a-zA-Z0-9_-]{1,64}\z") || project?.Project is not { Length: > 0 and <= 256 } path ||
                !Regex.IsMatch(path, @"\A(?:[A-Za-z0-9_][A-Za-z0-9_. -]*/)*[A-Za-z0-9_][A-Za-z0-9_. -]*\.csproj\z") || !ArtifactPathPolicy.IsValidPath(path))
                throw new ArgumentException("Invalid artifact project.", nameof(input));
            projects.Add(alias, new ArtifactProject { Project = path, BaselineInputs = Set(project.BaselineInputs, false, false) });
        }
        var effective = input with { Projects = projects, AllowedExtensions = Set(input.AllowedExtensions, true, true),
            AllowedDestinations = Set(input.AllowedDestinations, false, true), ProtectedPaths = Set(input.ProtectedPaths, false, true) };
        return new ArtifactPolicySnapshot(JsonSerializer.Serialize(effective));
    }

    public static ArtifactPolicySnapshot Restore(int version, string payload, string revision)
    {
        try
        {
            if (version != FormatVersion) throw new InvalidDataException("Unsupported artifact policy version.");
            var value = JsonSerializer.Deserialize<ArtifactGenerationConfig>(payload) ?? throw new InvalidDataException("Missing artifact policy.");
            var snapshot = Capture(value);
            if (snapshot.Payload != payload || snapshot.Revision != revision) throw new InvalidDataException("Invalid artifact policy payload or revision.");
            return snapshot;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        { throw new InvalidDataException("Invalid artifact policy payload.", ex); }
    }

    public ArtifactPathDecision EvaluateOutput(string? path) => ArtifactPathPolicy.EvaluateOutput(Settings, path);
    public ArtifactPathDecision EvaluateProtection(string? path) => ArtifactPathPolicy.EvaluateProtection(Settings, path);
    public ArtifactPathDecision EvaluateBaseline(string alias, string? path) => ArtifactPathPolicy.EvaluateBaseline(Settings, alias, path);
}
