using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

namespace CFactory.Core.TestImpact;

/// <summary>Builds a <see cref="ReferenceMap"/> from built assemblies read as metadata only; nothing is loaded or executed.</summary>
public static class ReferenceMapReader
{
    static readonly HashSet<string> TestAttributes = new(StringComparer.Ordinal)
    {
        "FactAttribute", "TheoryAttribute", "TestAttribute", "TestCaseAttribute", "TestCaseSourceAttribute",
        "TestMethodAttribute", "DataTestMethodAttribute",
    };

    static readonly HashSet<string> SetupAttributes = new(StringComparer.Ordinal)
    {
        "SetUpAttribute", "TearDownAttribute", "OneTimeSetUpAttribute", "OneTimeTearDownAttribute",
        "TestInitializeAttribute", "TestCleanupAttribute",
    };

    static readonly HashSet<string> FixtureMembers = new(StringComparer.Ordinal) { ".ctor", "InitializeAsync", "Dispose", "DisposeAsync" };

    /// <summary>Roslyn's metadata name for a file-local type: "&lt;FileName&gt;F" + checksum hex + "__" + declared name.</summary>
    static readonly Regex FileLocalName = new(@"^<[^>]*>F[0-9A-Fa-f]+__", RegexOptions.CultureInvariant);

    static readonly OpCode[] OneByte = new OpCode[256], TwoByte = new OpCode[256];

    static ReferenceMapReader()
    {
        foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static))
            if (field.GetValue(null) is OpCode op)
                (op.Size == 1 ? OneByte : TwoByte)[op.Value & 0xFF] = op;
    }

    public static ReferenceMap Read(IEnumerable<AssemblyImage> images)
    {
        var map = new ReferenceMap();
        var types = new List<TypeFacts>();
        var typeofs = new List<(MemberNode From, string Type)>();
        var enums = new Dictionary<string, PrimitiveTypeCode>(StringComparer.Ordinal);
        var readers = new List<PEReader>();
        try
        {
            var scanners = new List<ImageScanner>();
            foreach (var image in images)
            {
                if (image.Image.CanSeek) image.Image.Position = 0;
                var pe = new PEReader(image.Image, PEStreamOptions.LeaveOpen | PEStreamOptions.PrefetchEntireImage);
                readers.Add(pe);
                if (pe.HasMetadata) scanners.Add(new ImageScanner(image, pe, map, types, typeofs, enums));
            }
            // Enum underlying types first, so attribute arguments of enums from any read image decode correctly.
            foreach (var scanner in scanners) scanner.CollectEnums();
            foreach (var scanner in scanners) scanner.Scan();
        }
        finally
        {
            foreach (var pe in readers) pe.Dispose();
        }
        foreach (var (from, type) in typeofs)
            foreach (var member in map.MembersOf(type))
                from.AddReference(member.Id);
        var byName = new Dictionary<string, TypeFacts>(StringComparer.Ordinal);
        foreach (var facts in types) byName.TryAdd(facts.Name, facts);
        AddDispatch(map, types, byName);
        AddTests(map, types, byName);
        return map;
    }

    /// <summary>Links S::M to T::M for every repository-defined transitive super S of T; framework supers get no edge.
    /// A member that overrides or implements a framework super instead becomes reachable from T::"" and T::.ctor.</summary>
    static void AddDispatch(ReferenceMap map, List<TypeFacts> types, Dictionary<string, TypeFacts> byName)
    {
        foreach (var type in types)
        {
            var supers = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(type.Supers);
            while (pending.TryPop(out var super))
                if (supers.Add(super) && byName.TryGetValue(super, out var superFacts))
                    foreach (var next in superFacts.Supers) pending.Push(next);
            var own = map.MembersOf(type.Name).Where(n => Dispatchable(n.Member)).ToList();
            // An interface member may be implemented by a member inherited from a repository base class.
            var inherited = BaseChain(type, byName).Skip(1)
                .SelectMany(b => map.MembersOf(b.Name)).Where(n => Dispatchable(n.Member)).ToList();
            var repositoryNames = new HashSet<string>(StringComparer.Ordinal);
            var frameworkNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var super in supers)
            {
                var superMembers = map.MembersOf(super).Where(n => Dispatchable(n.Member)).ToList();
                if (!map.DefinesType(super))
                {
                    frameworkNames.UnionWith(superMembers.Select(n => n.Member));
                    continue;
                }
                repositoryNames.UnionWith(superMembers.Select(n => n.Member));
                var byMember = superMembers.ToLookup(n => n.Member, StringComparer.Ordinal);
                var implementers = byName.TryGetValue(super, out var facts) && facts.IsInterface ? own.Concat(inherited) : own;
                foreach (var member in implementers)
                    foreach (var superMember in byMember[ShortName(member.Member)])
                        if (superMember != member) map.AddDispatch(superMember, member);
            }
            if (!map.TryGet(type.Name, "", out var typeNode)) continue;
            var constructor = map.TryGet(type.Name, ".ctor", out var ctor) ? ctor : null;
            foreach (var member in own)
            {
                var name = ShortName(member.Member);
                if (repositoryNames.Contains(name) || !(type.OverrideNames.Contains(member.Member) || frameworkNames.Contains(name))) continue;
                map.AddDispatch(typeNode, member);
                if (constructor is not null) map.AddDispatch(constructor, member);
            }
        }
    }

    /// <summary>The type followed by its base classes that the read images define.</summary>
    static List<TypeFacts> BaseChain(TypeFacts type, Dictionary<string, TypeFacts> byName)
    {
        var chain = new List<TypeFacts> { type };
        for (var b = type.BaseType; b is not null && byName.TryGetValue(b, out var next) && !chain.Contains(next); b = next.BaseType)
            chain.Add(next);
        return chain;
    }

    static bool Dispatchable(string member) => member is not ("" or ".ctor" or ".cctor");

    /// <summary>Lists each test under every concrete fixture that runs it and links it to that fixture's setup members.</summary>
    static void AddTests(ReferenceMap map, List<TypeFacts> types, Dictionary<string, TypeFacts> byName)
    {
        foreach (var fixture in types.Where(t => t.IsConcrete))
        {
            var chain = BaseChain(fixture, byName);
            var listed = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < chain.Count && (i == 0 || fixture.IsTestAssembly); i++)
                foreach (var test in chain[i].Tests.Where(t => listed.Add(t.Member)))
                {
                    map.AddTest(new TestCase(fixture.Assembly, fixture.Name, test.Member, test.Id));
                    foreach (var owner in chain)
                        foreach (var member in map.MembersOf(owner.Name))
                            if (FixtureMembers.Contains(ShortName(member.Member)) || owner.Setups.Contains(member))
                                test.AddReference(member.Id);
                }
        }
    }

    /// <summary>The name after the last '.', so explicit interface implementations match the interface member.</summary>
    static string ShortName(string member)
    {
        var dot = member.LastIndexOf('.');
        return dot > 0 ? member[(dot + 1)..] : member;
    }

    /// <summary>The method name a compiler-generated name was made for: "&lt;Foo&gt;d__3", "&lt;&lt;Foo&gt;g__Local|0_0&gt;d" give "Foo".</summary>
    static string Inner(string generatedName)
    {
        var name = generatedName.TrimStart('<');
        var end = name.IndexOf('>');
        return end < 0 ? "" : name[..end];
    }

    sealed class TypeFacts(string name, string assembly, bool isTestAssembly, bool isConcrete, bool isInterface)
    {
        public string Name { get; } = name;
        public string Assembly { get; } = assembly;
        public bool IsTestAssembly { get; } = isTestAssembly;
        public bool IsConcrete { get; } = isConcrete;
        public bool IsInterface { get; } = isInterface;
        /// <summary>Member names of methods that override an inherited slot or are sealed interface implementations.</summary>
        public HashSet<string> OverrideNames { get; } = new(StringComparer.Ordinal);
        public string? BaseType { get; set; }
        public List<string> Supers { get; } = [];
        public List<MemberNode> Tests { get; } = [];
        public HashSet<MemberNode> Setups { get; } = [];
    }

    /// <summary>The nearest user-declared type of a definition. Method is the owner name taken from an enclosing
    /// compiler-generated type, if any; Generated is true when the definition itself is compiler-generated.</summary>
    readonly record struct UserType(string Name, string? Method, bool Generated);

    sealed class ImageScanner(AssemblyImage image, PEReader pe, ReferenceMap map, List<TypeFacts> types,
        List<(MemberNode From, string Type)> typeofs, Dictionary<string, PrimitiveTypeCode> enums)
        : ISignatureTypeProvider<string, int>, ICustomAttributeTypeProvider<string>
    {
        const string SystemType = "System.Type";

        readonly Dictionary<TypeDefinitionHandle, UserType> userTypes = [];
        readonly MetadataReader md = pe.GetMetadataReader();
        MemberNode? current;

        /// <summary>Records the underlying type of every enum this image defines, from its instance field value__.</summary>
        public void CollectEnums()
        {
            foreach (var handle in md.TypeDefinitions)
            {
                var definition = md.GetTypeDefinition(handle);
                if (definition.BaseType.Kind != HandleKind.TypeReference ||
                    ReferenceName((TypeReferenceHandle)definition.BaseType) != "System.Enum") continue;
                var user = User(handle);
                if (user.Name.Length == 0 || user.Generated) continue;
                foreach (var fieldHandle in definition.GetFields())
                {
                    var field = md.GetFieldDefinition(fieldHandle);
                    if ((field.Attributes & FieldAttributes.Static) != 0) continue;
                    var signature = md.GetBlobReader(field.Signature);
                    signature.ReadSignatureHeader();
                    enums[user.Name] = (PrimitiveTypeCode)signature.ReadSignatureTypeCode();
                    break;
                }
            }
        }

        public void Scan()
        {
            map.SetAssemblyReferences(image.Name,
                md.AssemblyReferences.Select(h => md.GetString(md.GetAssemblyReference(h).Name)).ToArray());
            foreach (var handle in md.TypeDefinitions)
            {
                var user = User(handle);
                if (user.Name.Length == 0) continue;
                var definition = md.GetTypeDefinition(handle);
                var facts = user.Generated ? null : ScanTypeHeader(definition, user.Name);
                foreach (var method in definition.GetMethods())
                    ScanMethod(md.GetMethodDefinition(method), user, facts);
                if (facts is null) continue;
                foreach (var field in definition.GetFields())
                    ScanField(md.GetFieldDefinition(field), user.Name);
                foreach (var property in definition.GetProperties())
                {
                    var definitionOfProperty = md.GetPropertyDefinition(property);
                    var accessors = definitionOfProperty.GetAccessors();
                    ScanAccessorAttributes(definitionOfProperty.GetCustomAttributes(), user, accessors.Getter, accessors.Setter);
                }
                foreach (var @event in definition.GetEvents())
                {
                    var definitionOfEvent = md.GetEventDefinition(@event);
                    var accessors = definitionOfEvent.GetAccessors();
                    ScanAccessorAttributes(definitionOfEvent.GetCustomAttributes(), user, accessors.Adder, accessors.Remover, accessors.Raiser);
                }
            }
            current = null;
        }

        /// <summary>Attributes on a property or event apply to each of its accessor nodes.</summary>
        void ScanAccessorAttributes(CustomAttributeHandleCollection attributes, UserType user, params MethodDefinitionHandle[] accessors)
        {
            foreach (var accessor in accessors.Where(a => !a.IsNil))
                ScanAttributes(attributes, map.Node(user.Name, MemberName(user, md.GetString(md.GetMethodDefinition(accessor).Name), isField: false)!));
        }

        TypeFacts ScanTypeHeader(TypeDefinition definition, string name)
        {
            map.Define(name);
            var attributes = definition.Attributes;
            var isConcrete = (attributes & TypeAttributes.Interface) == 0 &&
                ((attributes & TypeAttributes.Abstract) == 0 || (attributes & TypeAttributes.Sealed) != 0);
            var facts = new TypeFacts(name, image.Name, image.IsTestAssembly, isConcrete, (attributes & TypeAttributes.Interface) != 0);
            types.Add(facts);
            current = Define(name, "");
            if (!definition.BaseType.IsNil && ReferenceType(definition.BaseType) is { Length: > 0 } baseType)
            {
                facts.BaseType = baseType;
                facts.Supers.Add(baseType);
            }
            foreach (var implementation in definition.GetInterfaceImplementations())
                if (ReferenceType(md.GetInterfaceImplementation(implementation).Interface) is { Length: > 0 } contract)
                    facts.Supers.Add(contract);
            ScanAttributes(definition.GetCustomAttributes(), current);
            return facts;
        }

        void ScanMethod(MethodDefinition method, UserType user, TypeFacts? facts)
        {
            var raw = md.GetString(method.Name);
            var node = Define(user.Name, MemberName(user, raw, isField: false)!);
            current = node;
            method.DecodeSignature(this, 0);
            var attributes = ScanAttributes(method.GetCustomAttributes(), node);
            foreach (var parameter in method.GetParameters()) // sequence 0 is the return value
                ScanAttributes(md.GetParameter(parameter).GetCustomAttributes(), node);
            if (facts is not null && !raw.StartsWith('<'))
            {
                if (attributes.Overlaps(TestAttributes) && !facts.Tests.Contains(node)) facts.Tests.Add(node);
                if (attributes.Overlaps(SetupAttributes)) facts.Setups.Add(node);
                var flags = method.Attributes;
                if ((flags & MethodAttributes.Virtual) != 0 &&
                    ((flags & MethodAttributes.VtableLayoutMask) == MethodAttributes.ReuseSlot || (flags & MethodAttributes.Final) != 0))
                    facts.OverrideNames.Add(node.Member);
            }
            if (method.RelativeVirtualAddress != 0)
                ScanBody(pe.GetMethodBody(method.RelativeVirtualAddress));
        }

        void ScanField(FieldDefinition field, string type)
        {
            var name = md.GetString(field.Name);
            if (name.StartsWith('<')) return;
            var node = Define(type, name);
            current = node;
            field.DecodeSignature(this, 0);
            ScanAttributes(field.GetCustomAttributes(), node);
        }

        void ScanBody(MethodBodyBlock body)
        {
            if (!body.LocalSignature.IsNil) ReferenceMember(body.LocalSignature);
            foreach (var region in body.ExceptionRegions)
                if (region.Kind == ExceptionRegionKind.Catch) ReferenceType(region.CatchType);
            var il = body.GetILReader();
            while (il.RemainingBytes > 0)
            {
                var code = il.ReadByte();
                var op = code == 0xFE ? TwoByte[il.ReadByte()] : OneByte[code];
                switch (op.OperandType)
                {
                    case OperandType.InlineNone:
                        break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar:
                        il.Offset += 1;
                        break;
                    case OperandType.InlineVar:
                        il.Offset += 2;
                        break;
                    case OperandType.InlineI8 or OperandType.InlineR:
                        il.Offset += 8;
                        break;
                    case OperandType.InlineSwitch:
                        var targets = il.ReadInt32();
                        il.Offset += 4 * targets;
                        break;
                    case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType
                        or OperandType.InlineTok or OperandType.InlineSig:
                        ReferenceMember(MetadataTokens.EntityHandle(il.ReadInt32()));
                        break;
                    default:
                        il.Offset += 4;
                        break;
                }
            }
        }

        /// <summary>Adds attribute constructor edges and typeof(X) arguments; returns the attribute type simple names.</summary>
        HashSet<string> ScanAttributes(CustomAttributeHandleCollection handles, MemberNode owner)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var handle in handles)
            {
                current = owner;
                var attribute = md.GetCustomAttribute(handle);
                if (ReferenceMember(attribute.Constructor) is { } constructor)
                    names.Add(constructor.Type[(constructor.Type.LastIndexOfAny(['.', '+']) + 1)..]);
                CustomAttributeValue<string> value;
                try { value = attribute.DecodeValue(this); }
                catch (BadImageFormatException) { continue; } // a framework enum argument whose underlying type is not Int32
                foreach (var argument in value.FixedArguments) CollectTypeofs(owner, argument.Type, argument.Value);
                foreach (var argument in value.NamedArguments) CollectTypeofs(owner, argument.Type, argument.Value);
            }
            current = owner;
            return names;
        }

        void CollectTypeofs(MemberNode owner, string type, object? value)
        {
            if (value is ImmutableArray<CustomAttributeTypedArgument<string>> items)
                foreach (var item in items) CollectTypeofs(owner, item.Type, item.Value);
            else if (type == SystemType && value is string name)
                typeofs.Add((owner, name));
        }

        MemberNode Define(string type, string member)
        {
            var node = map.Node(type, member);
            node.Assembly = image.Name;
            node.InTestAssembly = image.IsTestAssembly;
            return node;
        }

        /// <summary>Adds an edge from the current member to what the handle names; returns the member node, if any.</summary>
        MemberNode? ReferenceMember(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.MethodDefinition:
                {
                    var method = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                    var user = User(method.GetDeclaringType());
                    return Link(user.Name, MemberName(user, md.GetString(method.Name), isField: false));
                }
                case HandleKind.FieldDefinition:
                {
                    var field = md.GetFieldDefinition((FieldDefinitionHandle)handle);
                    var user = User(field.GetDeclaringType());
                    return Link(user.Name, MemberName(user, md.GetString(field.Name), isField: true));
                }
                case HandleKind.MemberReference:
                {
                    var reference = md.GetMemberReference((MemberReferenceHandle)handle);
                    if (Parent(reference.Parent) is not { } parent) return null;
                    var isField = reference.GetKind() == MemberReferenceKind.Field;
                    return Link(parent.Name, MemberName(parent, md.GetString(reference.Name), isField));
                }
                case HandleKind.MethodSpecification:
                {
                    var specification = md.GetMethodSpecification((MethodSpecificationHandle)handle);
                    specification.DecodeSignature(this, 0);
                    return ReferenceMember(specification.Method);
                }
                case HandleKind.StandaloneSignature:
                {
                    var signature = md.GetStandaloneSignature((StandaloneSignatureHandle)handle);
                    if (signature.GetKind() == StandaloneSignatureKind.LocalVariables) signature.DecodeLocalSignature(this, 0);
                    else signature.DecodeMethodSignature(this, 0);
                    return null;
                }
                default:
                    ReferenceType(handle);
                    return null;
            }
        }

        MemberNode? Link(string type, string? member)
        {
            if (type.Length == 0 || member is null) return null;
            var node = map.Node(type, member);
            current?.AddReference(node.Id);
            return node;
        }

        /// <summary>The type owning a member reference; null when members on it are not meaningful (arrays, generic parameters).</summary>
        UserType? Parent(EntityHandle handle)
        {
            switch (handle.Kind)
            {
                case HandleKind.TypeDefinition:
                    return User((TypeDefinitionHandle)handle);
                case HandleKind.TypeReference:
                    return new UserType(ReferenceName((TypeReferenceHandle)handle), null, false);
                case HandleKind.TypeSpecification:
                {
                    var specification = md.GetTypeSpecification((TypeSpecificationHandle)handle);
                    specification.DecodeSignature(this, 0);
                    var blob = md.GetBlobReader(specification.Signature);
                    if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance) return null;
                    blob.ReadSignatureTypeCode(); // class or value type
                    return Parent(blob.ReadTypeHandle());
                }
                default:
                    return null;
            }
        }

        /// <summary>The node member name for a member of a (possibly compiler-generated) type; null when it gets no edge.</summary>
        static string? MemberName(UserType type, string member, bool isField)
        {
            if (isField) return type.Generated || member.StartsWith('<') ? null : member;
            if (type.Method is { } owner) return owner;
            if (member.StartsWith('<')) return Inner(member);
            return type.Generated ? "" : member;
        }

        string ReferenceType(EntityHandle handle) => handle.Kind switch
        {
            HandleKind.TypeDefinition => Touch(User((TypeDefinitionHandle)handle).Name),
            HandleKind.TypeReference => Touch(ReferenceName((TypeReferenceHandle)handle)),
            HandleKind.TypeSpecification => md.GetTypeSpecification((TypeSpecificationHandle)handle).DecodeSignature(this, 0),
            _ => "",
        };

        string Touch(string type)
        {
            if (type.Length > 0) current?.AddReference(map.Node(type, "").Id);
            return type;
        }

        UserType User(TypeDefinitionHandle handle)
        {
            if (userTypes.TryGetValue(handle, out var known)) return known;
            var definition = md.GetTypeDefinition(handle);
            var name = md.GetString(definition.Name);
            string? method = null;
            var generated = false;
            while (IsGenerated(name))
            {
                if (definition.GetDeclaringType().IsNil) return userTypes[handle] = new UserType("", null, true);
                generated = true;
                var inner = Inner(name);
                if (method is null && inner.Length > 0) method = inner;
                definition = md.GetTypeDefinition(definition.GetDeclaringType());
                name = md.GetString(definition.Name);
            }
            var parts = new List<string> { name };
            while (!definition.GetDeclaringType().IsNil)
            {
                definition = md.GetTypeDefinition(definition.GetDeclaringType());
                parts.Insert(0, md.GetString(definition.Name));
            }
            // Types inside a compiler-generated top-level type (<PrivateImplementationDetails>, <>z__ReadOnlyArray) are not user code.
            if (IsGenerated(parts[0])) return userTypes[handle] = new UserType("", null, true);
            return userTypes[handle] = new UserType(Qualify(md.GetString(definition.Namespace), parts), method, generated);
        }

        /// <summary>True for compiler-generated type names; a file-local type ("&lt;File&gt;F1A2B__Helper") is user code.</summary>
        static bool IsGenerated(string name) => name.StartsWith('<') && !FileLocalName.IsMatch(name);

        string ReferenceName(TypeReferenceHandle handle)
        {
            var reference = md.GetTypeReference(handle);
            var parts = new List<string> { md.GetString(reference.Name) };
            while (reference.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                reference = md.GetTypeReference((TypeReferenceHandle)reference.ResolutionScope);
                parts.Insert(0, md.GetString(reference.Name));
            }
            return Qualify(md.GetString(reference.Namespace), parts);
        }

        static string Qualify(string ns, List<string> nested) => (ns.Length > 0 ? ns + "." : "") + string.Join('+', nested);

        // ISignatureTypeProvider: type names only; instantiations collapse to their generic definition.
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "";
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => Touch(User(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => Touch(ReferenceName(handle));
        public string GetTypeFromSpecification(MetadataReader reader, int genericContext, TypeSpecificationHandle handle, byte rawTypeKind) =>
            reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
        public string GetSZArrayType(string elementType) => elementType;
        public string GetArrayType(string elementType, ArrayShape shape) => elementType;
        public string GetByReferenceType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments) => genericType;
        public string GetGenericMethodParameter(int genericContext, int index) => "";
        public string GetGenericTypeParameter(int genericContext, int index) => "";
        public string GetFunctionPointerType(MethodSignature<string> signature) => "";

        // ICustomAttributeTypeProvider: only System.Type arguments matter; their value is the serialized type name.
        public string GetSystemType() => SystemType;
        public bool IsSystemType(string type) => type == SystemType;
        public string GetTypeFromSerializedName(string name)
        {
            var end = name.IndexOfAny([',', '[']);
            return (end < 0 ? name : name[..end]).Trim();
        }
        public PrimitiveTypeCode GetUnderlyingEnumType(string type) =>
            enums.TryGetValue(type, out var underlying) ? underlying : PrimitiveTypeCode.Int32; // framework enums: assume Int32
    }
}
