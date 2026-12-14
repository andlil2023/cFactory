namespace CFactory.Core;

/// <summary>VSTest may report the file in UnitTest.storage, TestMethod.codeBase, or an assembly-qualified class.
/// Resolve only against the factory's already-discovered test binaries. Conflicting or absent hints are not proof.</summary>
internal sealed record FinalTrxProducer(string? Storage, string? CodeBase, string? Assembly)
{
    internal string? ResolvePath(TestImpact.ResolvedAssemblies map, string worktree)
    {
        if (Storage is null && CodeBase is null && Assembly is null) return null;
        bool Matches(string path)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (Assembly is not null && !string.Equals(Assembly, name, StringComparison.OrdinalIgnoreCase)) return false;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            bool FileMatches(string? hint)
            {
                if (hint is null) return true;
                string Normal(string p) => p.Replace(Path.DirectorySeparatorChar, '/');
                var value = Normal(hint);
                return value.Equals(Normal(path), comparison) || value.Equals(Normal(Path.GetRelativePath(worktree, path)), comparison)
                    || value.Equals(Path.GetFileName(path), comparison);
            }
            return FileMatches(Storage) && FileMatches(CodeBase);
        }
        // A bare filename that matches both copies cannot distinguish the one chosen by the mapper.
        var matches = map.TestAssemblies.Concat(map.Duplicates.Select(d => d.Duplicate)).Where(Matches).Take(2).ToArray();
        return matches is [var file] && map.TestAssemblies.Contains(file) ? RepairTestMethod.RelativeDll(worktree, file) : null;
    }
}
