using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace CFactory.Core;

/// <summary>Names of the existing verification commands eligible for task-level narrowing.
/// Legacy assignedProjects and VSTest installation paths in config JSON are no longer needed.</summary>
public sealed record TestImpactPilot
{
    public List<string> Replaces { get; init; } = [];

    public void Validate(IReadOnlyList<VerifyCommand> commands)
    {
        if (Replaces is not { Count: > 0 } || Replaces.Distinct().Count() != Replaces.Count ||
            Replaces.Any(n => commands.Count(c => c.Name == n &&
                Path.GetFileNameWithoutExtension(c.Command).Equals("dotnet", StringComparison.OrdinalIgnoreCase) &&
                c.Args.FirstOrDefault() == "test") != 1))
            throw new InvalidOperationException("replaces must name distinct configured dotnet test commands.");
    }
}

/// <summary>Actual TRX rows from one completed verification invocation, not inferred AC coverage.</summary>
public sealed record TaskTestVerificationEvidence(string Command, string Scope, IReadOnlyList<string> Classes,
    IReadOnlyList<SelectedTestActual> Results, int OmittedResults = 0)
{
    internal static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    public string? FallbackReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string>? ReviewFixtures { get; init; }
    public int OmittedPotentiallyRelevantResults { get; init; }
    public bool EvidenceLimited { get; init; }

    // Keep full rows in durable output. Review receives selected/changed fixtures and non-passes,
    // with an explicit omission count, instead of thousands of unrelated full-suite results.
    public TaskTestVerificationEvidence ForReview(IReadOnlyList<string> changed, int budget = TaskTestEvidenceFormatter.MaxCharacters) =>
        TaskTestEvidenceFormatter.Project(this, changed, budget);
}

/// <summary>A deterministic, task-local smoke selection; not a claim about transitive coverage.
/// The final candidate still has to pass the entire enrolled suite.</summary>
// Positive identification is syntax-only, not a C# semantic analysis.
internal enum FixtureIdentificationKind { Matching, Different, Unknown }
internal sealed record FixtureIdentification(FixtureIdentificationKind Kind, IReadOnlyList<string> Names, bool HasAttributes = false, bool IsPartial = false, bool Namespaced = false)
{
    public string? QualifiedName { get; init; }
    public bool CanUseClassFilter { get; init; }
}

internal static class FixtureFileIdentification
{
    private static readonly HashSet<string> ReservedKeywords = new(StringComparer.Ordinal)
    {
        "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
        "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
        "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
        "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
        "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
        "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
        "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
        "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
        "void", "volatile", "while", "__arglist", "__makeref", "__reftype", "__refvalue"
    };

    private static bool IsIdentifier(string token) => token.Length > 0 &&
        (char.IsAsciiLetter(token[0]) || token[0] == '_') && !ReservedKeywords.Contains(token);

    private static bool IsTypeDeclaration(SyntaxNode node) => node is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    // Exact modifiers exclude partial helpers, whose other declarations have not been checked.
    private static bool IsNonTestHelper(MemberDeclarationSyntax member) =>
        member is ClassDeclarationSyntax { BaseList: null } helper &&
        helper.Modifiers.Count == 2 &&
        helper.Modifiers.Any(m => m.IsKind(SyntaxKind.PrivateKeyword)) &&
        helper.Modifiers.Any(m => m.IsKind(SyntaxKind.SealedKeyword)) &&
        !helper.DescendantNodes().Any(node => node is AttributeListSyntax || IsTypeDeclaration(node));

    private static FixtureIdentification IdentifySyntax(string text, string full, FixtureIdentification unknown)
    {
        var root = ParseValid(text);
        if (root is null || root.DescendantTrivia(descendIntoTrivia: true).Any(t => t.IsDirective)) return unknown;

        // The previous positive subset used unescaped ASCII names and simple namespace/base names.
        static bool SimpleName(NameSyntax name)
        {
            var qualified = name is QualifiedNameSyntax;
            while (name is QualifiedNameSyntax q)
            {
                if (!ValidIdentifier(q.Right.Identifier.Text)) return false;
                name = q.Left;
            }
            return name is IdentifierNameSyntax id &&
                (ValidIdentifier(id.Identifier.Text) || !qualified && id.Identifier.Text == "object");
        }
        static bool ValidIdentifier(string value) => IsIdentifier(value) && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

        if (root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Any(n => !SimpleName(n.Name))) return unknown;
        var topLevelTypes = root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>()
            .Where(n => n.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax).ToArray();
        if (topLevelTypes.Any(n => n is RecordDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax)) return unknown;
        var classes = topLevelTypes.OfType<ClassDeclarationSyntax>().ToArray();
        if (classes.Length == 0) return unknown;
        foreach (var c in classes)
        {
            if (!ValidIdentifier(c.Identifier.Text) || c.OpenBraceToken.IsMissing || c.OpenBraceToken.RawKind == 0 ||
                c.Modifiers.Any(m => m.IsKind(SyntaxKind.AbstractKeyword) || m.IsKind(SyntaxKind.FileKeyword)) ||
                c.TypeParameterList is not null || c.ParameterList is not null || c.ConstraintClauses.Count != 0 ||
                c.BaseList?.Types.Any(b => b.Type is not NameSyntax name ? b.Type.ToString() != "object" : !SimpleName(name)) == true)
                return unknown;
        }
        var names = classes.Select(c => c.Identifier.Text).ToArray();
        // Preserve the old bracket hint: List<int>[] is not the simple T[] exemption.
        static bool SimpleEmptyRank(ArrayRankSpecifierSyntax rank)
        {
            var previous = rank.OpenBracketToken.GetPreviousToken().Text;
            return ValidIdentifier(previous) || previous is "]" or "bool" or "byte" or "sbyte" or "short" or "ushort" or
                "int" or "uint" or "long" or "ulong" or "char" or "float" or "double" or "decimal" or "string" or "object";
        }
        // Hints remain whole-file, even though nested classes are not fixture candidates.
        var hint = root.DescendantNodes().Any(n =>
            n is ClassDeclarationSyntax { BaseList: not null } or AttributeListSyntax or BracketedArgumentListSyntax or CollectionExpressionSyntax ||
            n is ArrayRankSpecifierSyntax rank && !(rank.Sizes.Count == 1 &&
                (rank.Sizes[0] is OmittedArraySizeExpressionSyntax && SimpleEmptyRank(rank) ||
                 rank.Parent is ArrayTypeSyntax array && array.Parent is ArrayCreationExpressionSyntax &&
                 (array.ElementType is IdentifierNameSyntax element && ValidIdentifier(element.Identifier.Text) || array.ElementType is PredefinedTypeSyntax) && rank.Sizes[0] is LiteralExpressionSyntax literal &&
                 literal.Token.Text.Length > 0 && literal.Token.Text.All(char.IsAsciiDigit))));
        var inferred = Path.GetFileNameWithoutExtension(full).Split('.')[0];
        return new(names.Length == 1 && names[0] == inferred ? FixtureIdentificationKind.Matching : FixtureIdentificationKind.Different,
            names, hint, classes.Any(c => c.Modifiers.LastOrDefault().IsKind(SyntaxKind.PartialKeyword)),
            classes.All(c => c.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any()))
        {
            // The dot-delimited filter misses nested tests, including any in an unchecked partial part.
            // Check every modifier independently of the historical, order-sensitive IsPartial hint.
            CanUseClassFilter = classes.Length == 1 &&
                !classes[0].Modifiers.Any(m => m.IsKind(SyntaxKind.PartialKeyword)) &&
                classes[0].Members.Where(IsTypeDeclaration).All(IsNonTestHelper),
            // Names were validated above. Render each namespace only once, without recursively
            // validating/rendering every prefix of a qualified namespace.
            QualifiedName = classes.Length == 1 && classes[0].Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any()
                ? string.Join('.', classes[0].Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse().Select(n => n.Name.ToString())
                    .Append(classes[0].Identifier.Text)) : null
        };
    }

    private static (string Text, string Full)? ReadSource(string root, string path, Func<string, FileAttributes> getAttributes)
    {
        try
        {
            var basePath = Path.GetFullPath(root);
            var full = Path.GetFullPath(path, basePath);
            var relative = Path.GetRelativePath(basePath, full);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return null;
            var current = basePath;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((getAttributes(current) & FileAttributes.ReparsePoint) != 0) return null;
            }
            var file = new FileInfo(full);
            if (file.Length > 1_000_000) return null;
            var text = File.ReadAllText(full);
            return text.Length > 1_000_000 ? null : (text, full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static SyntaxNode? ParseValid(string text)
    {
        var tree = CSharpSyntaxTree.ParseText(text);
        return tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ? null : tree.GetRoot();
    }

    private static SyntaxNode? ReadSyntax(string root, string path, Func<string, FileAttributes> getAttributes) =>
        ReadSource(root, path, getAttributes) is { } source ? ParseValid(source.Text) : null;

    internal static IReadOnlySet<string> DeclaredMethods(string root, string path)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var node = ReadSyntax(root, path, File.GetAttributes);
        if (node is null) return names;
        foreach (var type in node.DescendantNodes().OfType<ClassDeclarationSyntax>()
                     .Where(c => c.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                names.Add(type.Identifier.ValueText + "." + method.Identifier.ValueText);
        return names;
    }

    internal static FixtureIdentification Identify(string root, string path) => Identify(root, path, File.GetAttributes);

    internal static FixtureIdentification Identify(string root, string path, Func<string, FileAttributes> getAttributes)
    {
        var unknown = new FixtureIdentification(FixtureIdentificationKind.Unknown, []);
        return ReadSource(root, path, getAttributes) is { } source
            ? IdentifySyntax(source.Text, source.Full, unknown)
            : unknown;
    }
}

internal static class TaskTestSelection
{
    internal static string? Target(VerifyCommand command)
    {
        var args = command.Args;
        var target = args.ElementAtOrDefault(1);
        if (target is null || Path.GetExtension(target).ToLowerInvariant() is not (".csproj" or ".slnx" or ".sln")) return null;
        for (var i = 2; i < args.Count; i++)
        {
            if (args[i] is "-c" or "--configuration" or "-f" or "--framework" or "-v" or "--verbosity")
            {
                if (++i >= args.Count || args[i].StartsWith('-')) return null;
            }
            else if (args[i] is not ("--nologo" or "--no-restore" or "-nodeReuse:false" or "-p:UseSharedCompilation=false")) return null;
        }
        return target;
    }

    internal static (string[] Classes, string? FallbackReason, string[]? ReviewFixtures) Evaluate(string root, string project, IReadOnlyList<string> changed,
        TestInputOwnership? ownership = null)
    {
        var unsafeFiles = new List<string>();
        var reviewNames = new HashSet<string>(StringComparer.Ordinal);
        if (ownership?.Limitation is { } limitation) unsafeFiles.Add(limitation);
        foreach (var raw in changed)
        {
            var path = raw.Replace('\\', '/');
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            // Only evaluated compile ownership exempts production inputs. Test ownership wins
            // for files compiled into both kinds of project, including linked sources under src/.
            if (ownership is not null && ownership.ProductionFiles.Contains(path) && !ownership.TestFiles.Contains(path)) continue;
            var name = Path.GetFileNameWithoutExtension(path).Split('.')[0];
            var identification = FixtureFileIdentification.Identify(root, path);
            foreach (var fixture in identification.Names) reviewNames.Add(fixture);
            var reasons = new List<string>();
            if (ownership is not null && !ownership.TestFiles.Contains(path)) reasons.Add("compile ownership is unknown for the configured scope");
            if (!name.EndsWith("Tests", StringComparison.Ordinal)) reasons.Add("filename outside *Tests convention");
            if (identification.IsPartial && reasons.Count > 0) reasons.Add("nonconventional partial may contain tests in another file");
            if (identification.Kind != FixtureIdentificationKind.Matching) reasons.Add(identification.Kind.ToString());
            else if (!identification.Namespaced) reasons.Add("global fixture identity is not supported by the boundary filter");
            if (reasons.Count == 0 && !identification.CanUseClassFilter) reasons.Add("class filter cannot cover nested declarations or unchecked partial parts");
            if (reasons.Count > 0)
                unsafeFiles.Add((path.Length <= 256 ? path : path[..256] + "…") + " (" + string.Join("; ", reasons) + ")");
        }
        return unsafeFiles.Count > 0 ? ([], "Unsafe fixture identification: " + string.Join(", ", unsafeFiles.Take(16)) +
            (unsafeFiles.Count > 16 ? $"; and {unsafeFiles.Count - 16} more" : ""), reviewNames.ToArray()) : (Classes(root, project, changed, ownership), null, null);
    }

    internal static string[] Classes(string root, string project, IReadOnlyList<string> changed, TestInputOwnership? ownership = null)
    {
        var relative = Path.GetRelativePath(root, Path.GetFullPath(project, root)).Replace('\\', '/');
        if (relative.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(relative)) return [];
        var directory = (Path.GetDirectoryName(relative) ?? "").Replace('\\', '/');
        var prefix = directory.Length == 0 ? "" : directory + "/";
        var solution = !project.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in changed)
        {
            var path = raw.Replace('\\', '/');
            if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) return []; // project, settings, scripts, assets
            var name = Path.GetFileNameWithoutExtension(path).Split('.')[0]; // partial test classes
            if (name.Length == 0 || !char.IsAsciiLetter(name[0]) || !name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) return [];
            var inTestScope = ownership is not null ? ownership.TestFiles.Contains(path) :
                solution ? path.Split('/').Any(s => s.EndsWith(".Tests", StringComparison.Ordinal)) : path.StartsWith(prefix, StringComparison.Ordinal);
            if (inTestScope && name.EndsWith("Tests", StringComparison.Ordinal)) classes.Add(name);
            else if (!solution && File.Exists(Path.Combine(root, directory, name + "Tests.cs"))) classes.Add(name + "Tests");
            else sources.Add(name);
        }
        // A production-only change may have a consumer test in a differently named fixture.
        // Bound both I/O and selection width; if the search is ambiguous, keep the full command.
        if (!solution && classes.Count == 0 && sources.Count is > 0 and <= 32)
        {
            var dir = new DirectoryInfo(Path.Combine(root, directory));
            if (!dir.Exists) return [];
            long bytes = 0;
            try
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                    MaxRecursionDepth = 8, IgnoreInaccessible = false };
                foreach (var file in dir.EnumerateFiles("*Tests.cs", options))
                {
                    if ((bytes += file.Length) > 4_000_000) return [];
                    var name = Path.GetFileNameWithoutExtension(file.Name);
                    if (!name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')) continue;
                    var source = File.ReadAllText(file.FullName);
                    if (sources.Any(s => source.Contains(s, StringComparison.Ordinal))) classes.Add(name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
        return classes.Count is > 0 and <= 32 ? classes.ToArray() : [];
    }
}
