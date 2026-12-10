namespace CFactory.Core.TestImpact;

/// <summary>A built assembly to read as data. The reader never loads or executes it and never disposes the stream.</summary>
public sealed record AssemblyImage(string Name, Stream Image, bool IsTestAssembly);

/// <summary>One member of one type, keyed by name: overloads share a node, "" is the type itself.</summary>
public sealed class MemberNode
{
    readonly HashSet<int> references = [];

    internal MemberNode(int id, string type, string member)
    {
        Id = id;
        Type = type;
        Member = member;
    }

    public int Id { get; }

    /// <summary>Metadata type name: namespace, nested types joined by '+', generic arity as "`1".</summary>
    public string Type { get; }

    /// <summary>"" for the type-only node; otherwise the metadata member name (".ctor", "get_X", "Foo").</summary>
    public string Member { get; }

    /// <summary>Simple name of the read image that defines the member; "" when it is only referenced.</summary>
    public string Assembly { get; internal set; } = "";

    public bool InTestAssembly { get; internal set; }

    /// <summary>Ids of the nodes this member uses.</summary>
    public IReadOnlyCollection<int> References => references;

    internal void AddReference(int id)
    {
        if (id != Id) references.Add(id);
    }
}

public sealed record TestCase(string Assembly, string FixtureType, string Method, int NodeId)
{
    public string FullyQualifiedName => FixtureType + "." + Method;
}

/// <summary>Member-level reference graph of a repository's built assemblies, produced by <see cref="ReferenceMapReader"/>.</summary>
public sealed class ReferenceMap
{
    readonly List<MemberNode> nodes = [];
    readonly List<TestCase> tests = [];
    readonly Dictionary<(string Type, string Member), MemberNode> byKey = [];
    readonly Dictionary<string, (List<MemberNode> Members, IReadOnlyCollection<MemberNode> View)> byType = new(StringComparer.Ordinal);
    readonly HashSet<string> definedTypes = new(StringComparer.Ordinal);
    readonly HashSet<(int From, int To)> dispatch = [];
    readonly Dictionary<string, IReadOnlyCollection<string>> assemblyReferences = new(StringComparer.Ordinal);

    internal ReferenceMap() { }

    public IReadOnlyList<MemberNode> Nodes => nodes;

    public IReadOnlyList<TestCase> Tests => tests;

    public bool TryGet(string type, string member, out MemberNode node) => byKey.TryGetValue((type, member), out node!);

    /// <summary>Every node of the type, including the type-only node; empty if the type is unknown.</summary>
    public IReadOnlyCollection<MemberNode> MembersOf(string type) =>
        byType.TryGetValue(type, out var members) ? members.View : [];

    /// <summary>True when one of the read images defines the type.</summary>
    public bool DefinesType(string type) => definedTypes.Contains(type);

    /// <summary>True when the edge was added because the target overrides or implements the source.</summary>
    public bool IsDispatch(int fromNodeId, int toNodeId) => dispatch.Contains((fromNodeId, toNodeId));

    /// <summary>Simple names of the assemblies the image references in its metadata; empty for an unknown image.</summary>
    public IReadOnlyCollection<string> AssemblyReferences(string assembly) =>
        assemblyReferences.TryGetValue(assembly, out var names) ? names : [];

    internal MemberNode Node(string type, string member)
    {
        if (byKey.TryGetValue((type, member), out var node)) return node;
        node = new MemberNode(nodes.Count, type, member);
        nodes.Add(node);
        byKey[(type, member)] = node;
        if (!byType.TryGetValue(type, out var members))
        {
            var list = new List<MemberNode>();
            byType[type] = members = (list, list.AsReadOnly());
        }
        members.Members.Add(node);
        return node;
    }

    internal void Define(string type) => definedTypes.Add(type);

    internal void AddDispatch(MemberNode from, MemberNode to)
    {
        from.AddReference(to.Id);
        dispatch.Add((from.Id, to.Id));
    }

    internal void AddTest(TestCase test) => tests.Add(test);

    internal void SetAssemblyReferences(string assembly, IReadOnlyCollection<string> names) => assemblyReferences[assembly] = names;
}
