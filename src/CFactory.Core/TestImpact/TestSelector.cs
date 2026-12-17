namespace CFactory.Core.TestImpact;

/// <summary>What changed and what the task names. ProjectFiles are repository-relative .csproj paths with '/' separators.</summary>
public sealed record SelectionRequest(
    ChangeSet Changes,
    IReadOnlyList<string> ProjectFiles,
    IReadOnlyList<string> FixtureFiles,
    Func<string, string?> ReadCurrent,
    IReadOnlyList<string> RequiredTests)
{
    internal Func<TestCase, bool>? AdditionalDirect { get; init; }
}

/// <summary>Direct and OneHop are tests near a change. Unmappable has one list per test assembly, smallest first, excluding Direct and OneHop.
/// UnmatchedRequiredTests are the task's required tests that name no test in the map.</summary>
public sealed record TestSelection(
    IReadOnlyList<TestCase> Direct,
    IReadOnlyList<TestCase> OneHop,
    IReadOnlyList<IReadOnlyList<TestCase>> Unmappable,
    IReadOnlyList<string> LeftToFinalRun,
    IReadOnlyList<string> UnmatchedRequiredTests);

/// <summary>Picks the tests at distance zero and one from the changed members. A pure function of its inputs: it never widens to the full suite.</summary>
public static class TestSelector
{
    static readonly IComparer<TestCase> ByName = Comparer<TestCase>.Create((a, b) =>
    {
        var c = string.CompareOrdinal(a.FullyQualifiedName, b.FullyQualifiedName);
        return c != 0 ? c : string.CompareOrdinal(a.Assembly, b.Assembly);
    });

    public static TestSelection Select(ReferenceMap map, SelectionRequest request)
    {
        var testsByNode = map.Tests.ToLookup(t => t.NodeId);
        var distance = Search(map, ChangedNodes(map, request.Changes.Members));

        var direct = new HashSet<TestCase>();
        var oneHop = new HashSet<TestCase>();
        foreach (var (nodeId, d) in distance)
            foreach (var test in testsByNode[nodeId])
                (d == 0 ? direct : oneHop).Add(test);

        var fixtureTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in request.FixtureFiles)
            if (request.ReadCurrent(file) is { } text)
                fixtureTypes.UnionWith(ChangedMembers.DeclaredTypes(text));
        var required = request.RequiredTests.ToHashSet(StringComparer.Ordinal);
        direct.UnionWith(map.Tests.Where(t => fixtureTypes.Contains(t.FixtureType) || required.Contains(t.FullyQualifiedName) ||
            request.AdditionalDirect?.Invoke(t) == true));
        var known = map.Tests.Select(t => t.FullyQualifiedName).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<string> unmatchedRequired = [.. request.RequiredTests.Where(name => !known.Contains(name)).Distinct(StringComparer.Ordinal)];
        oneHop.ExceptWith(direct);

        var (perAssembly, leftToFinalRun) = OtherFileTests(map, request);
        var unmappable = perAssembly
            .Select(g => (IReadOnlyList<TestCase>)[.. g.Where(t => !direct.Contains(t) && !oneHop.Contains(t)).Order(ByName)])
            .Where(g => g.Count > 0)
            .OrderBy(g => g.Count)
            .ThenBy(g => g[0].Assembly, StringComparer.Ordinal)
            .ToList();

        return new TestSelection([.. direct.Order(ByName)], [.. oneHop.Order(ByName)], unmappable, [.. leftToFinalRun.Order(StringComparer.Ordinal)], unmatchedRequired);
    }

    static HashSet<int> ChangedNodes(ReferenceMap map, IReadOnlyList<ChangedMember> changed)
    {
        var nodes = new HashSet<int>();
        foreach (var (type, member, optional) in changed)
        {
            if (member != "*" && map.TryGet(type, member, out var node))
                nodes.Add(node.Id);
            else if (member != "*" && optional)
                continue; // a companion the build did not emit (no static constructor, no setter)
            else // the whole type, or a primary name the map lacks: a deleted member
                foreach (var n in map.MembersOf(type))
                    nodes.Add(n.Id);
        }
        return nodes;
    }

    /// <summary>0-1 BFS over reversed edges, ending at distance 1. Returns node id to distance.</summary>
    static Dictionary<int, int> Search(ReferenceMap map, HashSet<int> start)
    {
        var callers = new List<int>?[map.Nodes.Count];
        foreach (var node in map.Nodes)
            foreach (var callee in node.References)
                (callers[callee] ??= []).Add(node.Id);

        var distance = new Dictionary<int, int>();
        var queue = new LinkedList<int>();
        foreach (var id in start)
        {
            distance[id] = 0;
            queue.AddLast(id);
        }

        while (queue.Count > 0)
        {
            var to = queue.First!.Value;
            queue.RemoveFirst();
            if (callers[to] is not { } fromIds) continue;

            foreach (var from in fromIds)
            {
                var cost = map.Nodes[from].InTestAssembly || map.IsDispatch(from, to) ? 0 : 1;
                var next = distance[to] + cost;
                if (next > 1 || (distance.TryGetValue(from, out var known) && known <= next)) continue;
                distance[from] = next;
                if (cost == 0) queue.AddFirst(from);
                else queue.AddLast(from);
            }
        }
        return distance;
    }

    /// <summary>Tests of every test assembly that is, or references, the assembly of a changed non-C# file's project, grouped by assembly.</summary>
    static (List<List<TestCase>> PerAssembly, List<string> LeftToFinalRun) OtherFileTests(ReferenceMap map, SelectionRequest request)
    {
        var projects = request.ProjectFiles.Where(p => p.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)).ToList();
        var known = map.Nodes.Select(n => n.Assembly).Concat(map.Tests.Select(t => t.Assembly)).ToHashSet(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var left = new List<string>();

        foreach (var file in request.Changes.OtherFiles)
        {
            var added = false;
            foreach (var assembly in OwningAssemblies(file, projects, request.ReadCurrent).Where(known.Contains))
            {
                foreach (var test in map.Tests.Where(t => t.Assembly == assembly || map.AssemblyReferences(t.Assembly).Contains(assembly, StringComparer.Ordinal)))
                {
                    selected.Add(test.Assembly);
                    added = true;
                }
            }
            if (!added) left.Add(file);
        }

        var perAssembly = map.Tests.Where(t => selected.Contains(t.Assembly)).GroupBy(t => t.Assembly, StringComparer.Ordinal)
            .Select(g => g.ToList()).ToList();
        return (perAssembly, left);
    }

    /// <summary>Assembly names of the .csproj files in the nearest ancestor directory of the file that holds any.</summary>
    static IEnumerable<string> OwningAssemblies(string file, List<string> projects, Func<string, string?> readCurrent)
    {
        for (var dir = DirectoryOf(file); ; dir = DirectoryOf(dir))
        {
            var here = projects.Where(p => DirectoryOf(p) == dir).ToList();
            if (here.Count > 0)
                return here.Select(p => RepositoryAssemblies.AssemblyName(p, readCurrent(p)));
            if (dir.Length == 0)
                return [];
        }
    }

    static string DirectoryOf(string path)
    {
        var slash = path.LastIndexOf('/');
        return slash < 0 ? "" : path[..slash];
    }
}
