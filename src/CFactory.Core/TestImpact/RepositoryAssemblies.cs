using System.Text.RegularExpressions;

namespace CFactory.Core.TestImpact;

/// <summary>Assemblies found for a worktree. Test and production paths are absolute; project files are repository-relative with '/'.</summary>
public sealed record ResolvedAssemblies(IReadOnlyList<string> TestAssemblies, IReadOnlyList<string> ProductionAssemblies,
    IReadOnlyList<string> ProjectFiles, IReadOnlyList<string> UnmatchedPatterns);

public static class RepositoryAssemblies
{
    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static ResolvedAssemblies Resolve(string worktree, IReadOnlyList<string> patterns)
    {
        var root = Path.GetFullPath(worktree);
        var projects = FindProjects(root);
        var tests = new SortedSet<string>(StringComparer.Ordinal);
        var unmatched = new List<string>();
        foreach (var pattern in patterns)
        {
            var found = Match(root, pattern.Split('/', StringSplitOptions.RemoveEmptyEntries));
            if (found.Count == 0) unmatched.Add(pattern);
            foreach (var f in found) tests.Add(f);
        }

        var projectNames = projects.Select(p => Path.GetFileNameWithoutExtension(p)).ToHashSet(PathComparer);
        var testNames = tests.Select(t => Path.GetFileName(t)).ToHashSet(PathComparer);
        var production = new Dictionary<string, string>(PathComparer);
        foreach (var dir in tests.Select(t => Path.GetDirectoryName(t)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (dir is null || !Contained(root, dir)) continue;
            string[] dlls;
            try { dlls = Directory.GetFiles(dir, "*.dll"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dll in dlls.Order(StringComparer.Ordinal))
            {
                var file = Path.GetFileName(dll);
                if (testNames.Contains(file) || !projectNames.Contains(Path.GetFileNameWithoutExtension(file))) continue;
                if (!Contained(root, dll)) continue;
                production.TryAdd(file, dll);
            }
        }

        return new(tests.ToList(), production.Values.Order(StringComparer.Ordinal).ToList(),
            projects.Order(StringComparer.Ordinal).ToList(), unmatched.Order(StringComparer.Ordinal).ToList());
    }

    static List<string> FindProjects(string root)
    {
        var result = new List<string>();
        void Walk(string dir)
        {
            try
            {
                foreach (var file in Directory.GetFiles(dir, "*.csproj"))
                    result.Add(Path.GetRelativePath(root, file).Replace('\\', '/'));
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules") continue;
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    Walk(sub);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Walk(root);
        return result;
    }

    static List<string> Match(string root, string[] segments)
    {
        var results = new List<string>();
        if (segments.Length == 0 || segments.Any(s => s == "..")) return results;
        var options = OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase | RegexOptions.CultureInvariant : RegexOptions.CultureInvariant;
        var regexes = segments.Select(s => new Regex("^" + Regex.Escape(s).Replace("\\*", "[^/\\\\]*") + "$", options)).ToArray();
        void Walk(string dir, int index)
        {
            var last = index == segments.Length - 1;
            try
            {
                var entries = last ? Directory.GetFiles(dir) : Directory.GetDirectories(dir);
                foreach (var entry in entries)
                {
                    if (!regexes[index].IsMatch(Path.GetFileName(entry)) || !Contained(root, entry)) continue;
                    if (last) results.Add(Path.GetFullPath(entry));
                    else Walk(entry, index + 1);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Walk(root, 0);
        return results;
    }

    // Inside the worktree and no reparse point on any segment, as ReadSource does.
    internal static bool Contained(string root, string path)
    {
        try
        {
            var full = Path.GetFullPath(path, root);
            var relative = Path.GetRelativePath(root, full);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, PathComparison)) return false;
            var current = root;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
