namespace CFactory.Core;

/// <summary>Bind the case-preserving TRX codeBase to a binary already discovered in the worktree.
/// No path supplied by a checker is opened or resolved against an assumed working directory.</summary>
internal sealed record FinalTrxProducer(string? Storage, string? CodeBase, string? Assembly)
{
    internal string? ResolvePath(TestImpact.ResolvedAssemblies map, string worktree)
    {
        if (CodeBase is null) return null;
        static string Normal(string p) => p.Replace(Path.DirectorySeparatorChar, '/');
        var code = Normal(CodeBase);
        // The mapped paths are absolute. Windows can host case-sensitive directories; do not
        // use filesystem-default case comparison, even if a second locator appears to agree.
        var file = map.TestAssemblies.FirstOrDefault(p => Normal(p) == code);
        if (file is null) return null;
        var name = Path.GetFileNameWithoutExtension(file);
        if (Assembly is not null && !string.Equals(Assembly, name, StringComparison.OrdinalIgnoreCase)) return null;

        var relative = RepairTestMethod.RelativeDll(worktree, file);
        if (Storage is not null)
        {
            // VSTest can lowercase storage. It can corroborate an exact codeBase, never
            // establish identity or override codeBase. Other casing differences are conflicts.
            var storage = Normal(Storage);
            bool Agrees(string expected) => storage == expected || storage == expected.ToLowerInvariant();
            if (!Agrees(code) && !Agrees(relative) && !Agrees(Path.GetFileName(file))) return null;
        }
        return relative;
    }
}
