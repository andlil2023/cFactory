using System.Text.RegularExpressions;

namespace CFactory.Core;

/// <summary>Globs anchored at the repository root: * and ? stay inside a folder, ** crosses folders; case is ignored.</summary>
public static class RuleGlob
{
    public static bool IsMatch(string glob, string path) =>
        Regex.IsMatch(path.Replace('\\', '/'), ToRegex(glob), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>True when the glob has neither '/' nor "**", so it only matches in the repository root.</summary>
    public static bool LooksUnanchored(string glob) => !glob.Contains('/') && !glob.Contains("**");

    private static string ToRegex(string glob)
    {
        var pattern = Regex.Escape(glob)
            .Replace(@"\*\*/", "(?:.*/)?")
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]");
        return "^" + pattern + "$";
    }
}
