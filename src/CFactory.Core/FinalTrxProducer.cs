namespace CFactory.Core;

/// <summary>VSTest may report the file in UnitTest.storage, TestMethod.codeBase, or an assembly-qualified class.
/// Resolve only against the factory's already-discovered test binaries. Conflicting or absent hints are not proof.</summary>
internal sealed record FinalTrxProducer(string? Storage, string? CodeBase, string? Assembly)
{
    internal string? ResolvePath(TestImpact.ResolvedAssemblies map, string worktree)
    {
        static string Normal(string p) => p.Replace(Path.DirectorySeparatorChar, '/');
        bool Matches(string path)
        {
            // The final checker may run outside the task glob or change directories. The map
            // supplies absolute paths: require one such literal locator, not a unique filename,
            // assembly, or suffix. Do not resolve a path supplied by a checker against our cwd.
            var absolute = Normal(path);
            if (!(CodeBase is not null && Normal(CodeBase) == absolute) &&
                !(Storage is not null && Normal(Storage) == absolute)) return false;
            var name = Path.GetFileNameWithoutExtension(path);
            if (Assembly is not null && !string.Equals(Assembly, name, StringComparison.OrdinalIgnoreCase)) return false;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool FileMatches(string? hint)
            {
                if (hint is null) return true;
                var value = Normal(hint);
                return value.Equals(absolute, comparison) || value.Equals(Normal(Path.GetRelativePath(worktree, path)), comparison)
                    || value.Equals(Path.GetFileName(path), comparison);
            }
            return FileMatches(Storage) && FileMatches(CodeBase);
        }
        // Even a located producer cannot authorize verification against a different, preferred copy.
        var matches = map.TestAssemblies.Concat(map.Duplicates.Select(d => d.Duplicate)).Where(Matches).Take(2).ToArray();
        return matches is [var file] && map.TestAssemblies.Contains(file) ? RepairTestMethod.RelativeDll(worktree, file) : null;
    }
}
