using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Result of a lexical artifact policy query.</summary>
public enum ArtifactPathDecision { InvalidInput, NoMatch, Match }

/// <summary>Lexical validation for repository-relative artifact declarations and names.</summary>
public static class ArtifactPathPolicy
{
    private static readonly Regex DeviceName = new(@"\A(?:CON|CONIN\$|CONOUT\$|PRN|AUX|NUL|COM[1-9¹²³]|LPT[1-9¹²³]) *(?:\.|\z)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly HashSet<string> SupportedSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".json", ".xml", ".csv", ".yaml", ".snap", ".verified.txt"
    };

    public static bool IsSupportedSuffix(string? suffix) => suffix is not null && SupportedSuffixes.Contains(suffix);

    /// <summary>Evaluates a concrete output name against validated repository settings; does not authorize filesystem access.</summary>
    public static ArtifactPathDecision EvaluateOutput(ArtifactGenerationConfig settings, string? path)
    {
        if (!IsValidPath(path)) return ArtifactPathDecision.InvalidInput;

        return settings.AllowedDestinations?.Any(glob => RuleGlob.IsMatch(glob, path!)) == true &&
               settings.AllowedExtensions?.Any(suffix => path!.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) == true
            ? ArtifactPathDecision.Match
            : ArtifactPathDecision.NoMatch;
    }

    /// <summary>Evaluates protection independently of output eligibility; does not authorize filesystem access.</summary>
    public static ArtifactPathDecision EvaluateProtection(ArtifactGenerationConfig settings, string? path)
    {
        if (!IsValidPath(path)) return ArtifactPathDecision.InvalidInput;

        return settings.ProtectedPaths?.Any(glob => RuleGlob.IsMatch(glob, path!)) == true
            ? ArtifactPathDecision.Match
            : ArtifactPathDecision.NoMatch;
    }

    /// <summary>Evaluates baseline permission for one project; does not authorize filesystem access.</summary>
    public static ArtifactPathDecision EvaluateBaseline(ArtifactGenerationConfig settings, string projectAlias, string? path)
    {
        if (!IsValidPath(path)) return ArtifactPathDecision.InvalidInput;

        return settings.Projects?.TryGetValue(projectAlias, out var project) == true &&
               project.BaselineInputs?.Any(glob => RuleGlob.IsMatch(glob, path!)) == true
            ? ArtifactPathDecision.Match
            : ArtifactPathDecision.NoMatch;
    }

    /// <summary>Checks spelling only; does not access the filesystem or resolve links.</summary>
    public static bool IsValidPath(string? path, bool allowGlobs = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        foreach (var component in path.Split('/'))
        {
            if (component.Length == 0 || component is "." or ".." ||
                component.EndsWith('.') || component.EndsWith(' ') ||
                component.Equals(".git", StringComparison.OrdinalIgnoreCase) || DeviceName.IsMatch(component))
                return false;
            foreach (var c in component)
                if (char.IsControl(c) || c is '\\' or ':' or '<' or '>' or '"' or '|' ||
                    (!allowGlobs && c is '*' or '?'))
                    return false;
        }
        return true;
    }
}
