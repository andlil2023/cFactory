using System.Text.RegularExpressions;

namespace CFactory.Core;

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
