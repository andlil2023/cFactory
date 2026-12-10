using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core.TestImpact;

/// <summary>Assemblies found for a worktree. Test and production paths are absolute, one per simple name; project files are
/// repository-relative with '/'. Duplicates lists each test assembly copy that lost to the one kept; SkippedTestAssemblies
/// are matched test assemblies whose name no project builds. ProjectAssemblyNames maps each project file to its assembly name.</summary>
public sealed record ResolvedAssemblies(IReadOnlyList<string> TestAssemblies, IReadOnlyList<string> ProductionAssemblies,
    IReadOnlyList<string> ProjectFiles, IReadOnlyList<string> UnmatchedPatterns)
{
    public IReadOnlyList<(string Duplicate, string Kept)> Duplicates { get; init; } = [];
    public IReadOnlyList<string> SkippedTestAssemblies { get; init; } = [];
    public IReadOnlyDictionary<string, string> ProjectAssemblyNames { get; init; } = new Dictionary<string, string>();
}

/// <summary>Finds the built assemblies of a worktree. It only reads the file system and writes no log: callers report what it skipped.</summary>
public static class RepositoryAssemblies
{
    static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    static readonly HashSet<string> SkippedDirectories = new(PathComparer) { "bin", "obj", "node_modules" };

    public static ResolvedAssemblies Resolve(string worktree, IReadOnlyList<string> patterns)
    {
        var root = Path.GetFullPath(worktree);
        var projects = FindProjects(root);
        var assemblyNames = projects.ToDictionary(p => p, p => AssemblyName(p, ReadProject(root, p)), StringComparer.Ordinal);
        // Directories of the projects that build each assembly name: a copy under one of them is the owner's copy.
        var owners = assemblyNames.GroupBy(p => p.Value, PathComparer).ToDictionary(g => g.Key,
            g => g.Select(p => Path.GetFullPath(Path.GetDirectoryName(p.Key) ?? "", root)).ToList(), PathComparer);

        var matched = new SortedSet<string>(StringComparer.Ordinal);
        var unmatched = new List<string>();
        foreach (var pattern in patterns)
        {
            var found = Match(root, pattern.Split('/', StringSplitOptions.RemoveEmptyEntries));
            if (found.Count == 0) unmatched.Add(pattern);
            foreach (var f in found) matched.Add(f);
        }

        var tests = new List<string>();
        var duplicates = new List<(string Duplicate, string Kept)>();
        var skipped = new List<string>();
        foreach (var copies in matched.GroupBy(SimpleName, PathComparer))
        {
            if (!owners.TryGetValue(copies.Key, out var ownerDirectories))
            {
                skipped.AddRange(copies);
                continue;
            }
            var kept = Choose(copies, ownerDirectories);
            tests.Add(kept);
            duplicates.AddRange(copies.Where(c => c != kept).Select(c => (c, kept)));
        }

        var testNames = matched.Select(SimpleName).ToHashSet(PathComparer);
        var production = new List<string>();
        foreach (var dir in tests.Select(Path.GetDirectoryName).Distinct(StringComparer.Ordinal))
        {
            if (dir is null || !Contained(root, dir)) continue;
            string[] dlls;
            try { dlls = Directory.GetFiles(dir, "*.dll"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var dll in dlls)
            {
                var name = SimpleName(dll);
                if (!dll.EndsWith(".dll", PathComparison) || testNames.Contains(name) || !owners.ContainsKey(name)) continue;
                if (Contained(root, dll)) production.Add(dll);
            }
        }
        var chosenProduction = production.GroupBy(SimpleName, PathComparer).Select(g => Choose(g, owners[g.Key]));

        return new(tests.Order(StringComparer.Ordinal).ToList(), chosenProduction.Order(StringComparer.Ordinal).ToList(),
            projects.Order(StringComparer.Ordinal).ToList(), unmatched.Order(StringComparer.Ordinal).ToList())
        {
            Duplicates = duplicates,
            SkippedTestAssemblies = skipped.Order(StringComparer.Ordinal).ToList(),
            ProjectAssemblyNames = assemblyNames,
        };
    }

    /// <summary>The assembly name a project builds: the first AssemblyName element without a Condition attribute, read as
    /// plain XML and never evaluated. Falls back to the file name when there is none, the text is not XML, or the value
    /// uses an MSBuild property.</summary>
    public static string AssemblyName(string projectFile, string? text)
    {
        var fallback = Path.GetFileNameWithoutExtension(projectFile);
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using var reader = XmlReader.Create(new StringReader(text), settings);
            var value = XDocument.Load(reader).Descendants()
                .FirstOrDefault(e => e.Name.LocalName == "AssemblyName" && e.Attribute("Condition") is null)?.Value.Trim();
            return string.IsNullOrEmpty(value) || value.Contains("$(", StringComparison.Ordinal) ? fallback : value;
        }
        catch (XmlException) { return fallback; }
    }

    /// <summary>One copy per name: the owner's copy, then the newest, then the first path in ordinal order.</summary>
    static string Choose(IEnumerable<string> copies, List<string> ownerDirectories) => copies
        .OrderByDescending(c => ownerDirectories.Any(d =>
            c.StartsWith(Path.TrimEndingDirectorySeparator(d) + Path.DirectorySeparatorChar, PathComparison)))
        .ThenByDescending(LastWrite)
        .ThenBy(c => c, StringComparer.Ordinal)
        .First();

    static DateTime LastWrite(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
    }

    static string SimpleName(string path) => Path.GetFileNameWithoutExtension(path);

    static string? ReadProject(string root, string relative)
    {
        try { return File.ReadAllText(Path.GetFullPath(relative, root)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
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
                    if (name.StartsWith('.') || SkippedDirectories.Contains(name)) continue;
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
