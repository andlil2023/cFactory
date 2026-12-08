namespace CFactory.Core;

internal sealed record ProjectTestScope(string Target, string[] Classes);

internal static class ProjectFallbackPlan
{
    // Only called for an initially empty solution selection. Never infer ownership from a filename.
    public static ProjectTestScope[]? Create(string root, IReadOnlyList<string> changed, TestInputOwnership ownership)
    {
        if (ownership.Limitation is not null || ownership.Projects is not { CanDispatchProjects: true } graph) return null;
        var paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var inputs = new Dictionary<string, HashSet<string>>(paths);
        foreach (var raw in changed)
        {
            var file = raw.Replace('\\', '/');
            // A deleted/renamed-away file may have additional owners in the old graph.
            if (!File.Exists(Path.Combine(root, file))) return null;
            var md = file.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
            if (!md && !file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return null;
            var owners = graph.Projects.Where(p => p.Value.CompileFiles.Contains(file)).Select(p => p.Key).ToHashSet(paths);
            if (owners.Count > 0) inputs[file] = owners;
            else if (!md) return null;
        }
        var covered = new HashSet<string>(paths);
        var plan = new List<ProjectTestScope>();
        foreach (var target in graph.Roots.Order(StringComparer.Ordinal))
        {
            if (!graph.Projects[target].IsTestProject) continue;
            var closure = new HashSet<string>(paths);
            var pending = new Stack<string>([target]);
            while (pending.TryPop(out var next))
            {
                if (!closure.Add(next)) continue;
                if (!graph.Projects.TryGetValue(next, out var item)) return null;
                foreach (var reference in item.ProjectReferences) pending.Push(reference);
            }
            var affected = inputs.Where(p => p.Value.Overlaps(closure)).ToArray();
            if (affected.Length == 0) continue;
            covered.UnionWith(closure);
            // A change in a dependency can affect arbitrary fixtures in this consumer. A
            // change exclusively to its own test files can retain the ordinary class filter.
            var direct = affected.All(p => p.Key.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                p.Value.Where(closure.Contains).All(owner => paths.Equals(owner, target)));
            var classes = direct ? TaskTestSelection.Evaluate(root, target, affected.Select(p => p.Key).ToArray(), ownership).Classes : [];
            plan.Add(new(target, classes));
        }
        return plan.Count > 0 && inputs.Values.All(owners => owners.IsSubsetOf(covered)) ? plan.ToArray() : null;
    }
}
