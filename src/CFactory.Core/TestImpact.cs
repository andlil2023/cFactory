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

    private static FixtureIdentification IdentifySyntax(string text, string full, FixtureIdentification unknown)
    {
        var tree = CSharpSyntaxTree.ParseText(text);
        var root = tree.GetRoot();
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error) ||
            root.DescendantTrivia(descendIntoTrivia: true).Any(t => t.IsDirective)) return unknown;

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
        if (root.DescendantNodes().Any(n => n is RecordDeclarationSyntax or StructDeclarationSyntax or InterfaceDeclarationSyntax)) return unknown;
        var classes = root.DescendantNodes().OfType<ClassDeclarationSyntax>().ToArray();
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
        var hint = classes.Any(c => c.BaseList is not null) || root.DescendantNodes().Any(n =>
            n is AttributeListSyntax or BracketedArgumentListSyntax or CollectionExpressionSyntax ||
            n is ArrayRankSpecifierSyntax rank && !(rank.Sizes.Count == 1 &&
                (rank.Sizes[0] is OmittedArraySizeExpressionSyntax ||
                 rank.Parent is ArrayTypeSyntax array && array.Parent is ArrayCreationExpressionSyntax &&
                 (array.ElementType is IdentifierNameSyntax element && ValidIdentifier(element.Identifier.Text) || array.ElementType is PredefinedTypeSyntax) && rank.Sizes[0] is LiteralExpressionSyntax literal &&
                 literal.Token.Text.Length > 0 && literal.Token.Text.All(char.IsAsciiDigit))));
        var inferred = Path.GetFileNameWithoutExtension(full).Split('.')[0];
        return new(names.Length == 1 && names[0] == inferred ? FixtureIdentificationKind.Matching : FixtureIdentificationKind.Different,
            names, hint, classes.Any(c => c.Modifiers.LastOrDefault().IsKind(SyntaxKind.PartialKeyword)),
            classes.All(c => c.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Any()));
    }

    internal static FixtureIdentification Identify(string root, string path)
    {
        var unknown = new FixtureIdentification(FixtureIdentificationKind.Unknown, []);
        try
        {
            var basePath = Path.GetFullPath(root);
            var full = Path.GetFullPath(path, basePath);
            var relative = Path.GetRelativePath(basePath, full);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)) return unknown;
            var current = basePath;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return unknown;
            }
            var file = new FileInfo(full);
            if (file.Length > 1_000_000) return unknown;
            var text = File.ReadAllText(full);
            if (text.Length > 1_000_000) return unknown;
            return IdentifySyntax(text, full, unknown);
#if false
            var tokens = new List<string>();
            for (var i = 0; i < text.Length;)
            {
                var c = text[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    i += 2; while (i < text.Length && text[i] is not ('\n' or '\r' or '\u0085' or '\u2028' or '\u2029')) i++;
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
                {
                    var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) return unknown;
                    i = end + 2; continue;
                }
                // Ordinary quoted literals are opaque; interpolated, verbatim and raw forms
                // remain unsupported. Do not let their contents masquerade as declarations.
                if (c is '"' or '\'')
                {
                    var quote = c;
                    if (quote == '"' && i + 2 < text.Length && text[i + 1] == '"' && text[i + 2] == '"') return unknown;
                    i++;
                    var closed = false;
                    while (i < text.Length)
                    {
                        c = text[i++];
                        if (c is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029') return unknown;
                        if (c == '\\')
                        {
                            if (i == text.Length || text[i] is '\r' or '\n' or '\u0085' or '\u2028' or '\u2029') return unknown;
                            i++;
                        }
                        else if (c == quote) { closed = true; break; }
                    }
                    if (!closed) return unknown;
                    tokens.Add("<literal>");
                    continue;
                }
                if (c is '#' or '@' or '$' or '\\') return unknown;
                if (char.IsAsciiLetter(c) || c == '_')
                {
                    var start = i++;
                    while (i < text.Length && (char.IsAsciiLetterOrDigit(text[i]) || text[i] == '_')) i++;
                    tokens.Add(text[start..i]);
                }
                else { tokens.Add(c.ToString()); i++; }
            }
            var depth = 0;
            foreach (var token in tokens)
            {
                if (token == "{") depth++;
                else if (token == "}" && --depth < 0) return unknown;
            }
            if (depth != 0) return unknown;
            // Record namespace ownership at each token, rather than assuming any namespace
            // somewhere in a file also contains a global declaration.
            var namespaceTokens = new bool[tokens.Count];
            var namespaceNames = new string[tokens.Count];
            var braceNames = new Dictionary<int, string>();
            var parentNames = new Stack<string>();
            var currentNamespace = "";
            var namespaceBraces = new HashSet<int>();
            var namespaceDepths = new Stack<int>();
            var fileNamespace = false;
            var braceDepth = 0;
            for (var n = 0; n < tokens.Count; n++)
            {
                namespaceTokens[n] = fileNamespace || namespaceDepths.Count > 0;
                namespaceNames[n] = currentNamespace;
                if (tokens[n] == "namespace")
                {
                    var end = n + 1;
                    var expectName = true;
                    while (end < tokens.Count && tokens[end] is not (";" or "{"))
                    {
                        if (expectName ? !IsIdentifier(tokens[end]) : tokens[end] != ".") return unknown;
                        expectName = !expectName;
                        end++;
                    }
                    if (end == tokens.Count || expectName) return unknown;
                    var namespaceName = string.Concat(tokens.Skip(n + 1).Take(end - n - 1));
                    if (tokens[end] == ";") { fileNamespace = true; currentNamespace = namespaceName; }
                    else { namespaceBraces.Add(end); braceNames[end] = namespaceName; }
                }
                if (tokens[n] == "{")
                {
                    braceDepth++;
                    if (namespaceBraces.Contains(n))
                    {
                        namespaceDepths.Push(braceDepth);
                        parentNames.Push(currentNamespace);
                        currentNamespace = currentNamespace.Length == 0 ? braceNames[n] : currentNamespace + "." + braceNames[n];
                    }
                }
                else if (tokens[n] == "}")
                {
                    if (namespaceDepths.TryPeek(out var namespaceDepth) && namespaceDepth == braceDepth) { namespaceDepths.Pop(); currentNamespace = parentNames.Pop(); }
                    braceDepth--;
                }
            }
            var names = new List<string>();
            var namespaced = true;
            string? qualifiedName = null;
            var isPartial = false;
            var declarationSyntax = false;
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] != "[") continue;
                // Only recognize simple array type suffixes and simple new T[number]
                // allocations. Everything else may be an attribute or unsupported syntax.
                var arrayType = i > 0 && i + 1 < tokens.Count && tokens[i + 1] == "]" &&
                    (IsIdentifier(tokens[i - 1]) || tokens[i - 1] is "]" or "bool" or "byte" or "sbyte" or "short" or "ushort" or "int" or "uint" or "long" or "ulong" or "char" or "float" or "double" or "decimal" or "string" or "object");
                // Digits are individual tokens; consume the entire decimal dimension.
                var end = i + 1;
                while (end < tokens.Count && tokens[end].Length == 1 && char.IsAsciiDigit(tokens[end][0])) end++;
                var allocation = i >= 2 && tokens[i - 2] == "new" && end > i + 1 &&
                    end < tokens.Count && tokens[end] == "]";
                if (!arrayType && !allocation) declarationSyntax = true;
            }
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] is "record" or "struct" or "interface") return unknown;
                if (tokens[i] != "class") continue;
                // File-local types have compiler-generated runtime names, not the source name.
                for (var modifier = i - 1; modifier >= 0 && tokens[modifier] is not (";" or "{" or "}" or "]"); modifier--)
                    if (tokens[modifier] is "file" or "abstract") return unknown;
                isPartial |= i > 0 && tokens[i - 1] == "partial";
                if (i + 1 == tokens.Count || !IsIdentifier(tokens[i + 1])) return unknown;
                // Generic classes, primary constructors and malformed/constraint syntax are
                // outside this positive subset; never turn a constraint into a name.
                if (i + 2 >= tokens.Count || tokens[i + 2] is not ("{" or ":")) return unknown;
                if (tokens[i + 2] == ":")
                {
                    declarationSyntax = true;
                    // Only simple qualified base-type names are recognized here.
                    var j = i + 3;
                    var expectName = true;
                    while (j < tokens.Count && tokens[j] != "{")
                    {
                        var token = tokens[j++];
                        if (expectName)
                        {
                            // The predefined type object is valid only as a whole base type,
                            // never as a class name or part of a qualified name.
                            if (token == "object")
                            {
                                if ((j > i + 4 && tokens[j - 2] == ".") ||
                                    (j < tokens.Count && tokens[j] == ".")) return unknown;
                            }
                            else if (!IsIdentifier(token)) return unknown;
                        }
                        else if (token is not ("." or ",")) return unknown;
                        expectName = !expectName;
                    }
                    if (j == tokens.Count || expectName) return unknown;
                }
                namespaced &= namespaceTokens[i];
                qualifiedName = namespaceNames[i].Length > 0 ? namespaceNames[i] + "." + tokens[i + 1] : null;
                names.Add(tokens[++i]);
            }
            if (names.Count == 0) return unknown;
            var inferred = Path.GetFileNameWithoutExtension(full).Split('.')[0];
            return new(names.Count == 1 && names[0] == inferred ? FixtureIdentificationKind.Matching : FixtureIdentificationKind.Different, names, declarationSyntax, isPartial, namespaced) { QualifiedName = names.Count == 1 ? qualifiedName : null };
#endif
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return unknown;
        }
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
