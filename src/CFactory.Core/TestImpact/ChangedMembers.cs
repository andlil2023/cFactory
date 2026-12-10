using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CFactory.Core.TestImpact;

/// <summary>A member touched by a diff. Type is the metadata name used by <see cref="MemberNode.Type"/>; Member "*" means the whole type.</summary>
public sealed record ChangedMember(string Type, string Member, bool Optional = false);

/// <summary>Members touched by a diff, plus changed repository-relative paths that are neither C# nor Markdown.</summary>
public sealed record ChangeSet(IReadOnlyList<ChangedMember> Members, IReadOnlyList<string> OtherFiles);

/// <summary>Maps a unified diff to the members it touches, using Roslyn syntax only. Makes no git calls.</summary>
public static partial class ChangedMembers
{
    const string WholeType = "*";

    /// <summary>readCurrent returns the worktree text of a repository-relative path, or null when absent.</summary>
    public static ChangeSet From(string unifiedDiff, Func<string, string?> readCurrent)
    {
        var members = new HashSet<ChangedMember>();
        var others = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in ParseDiff(unifiedDiff))
            Apply(file, readCurrent, members, others);
        // A name written in the syntax somewhere in the diff is primary, even where it is also a companion elsewhere.
        members.RemoveWhere(m => m.Optional && members.Contains(m with { Optional = false }));

        return new ChangeSet(
            [.. members.OrderBy(m => m.Type, StringComparer.Ordinal).ThenBy(m => m.Member, StringComparer.Ordinal)],
            [.. others.Order(StringComparer.Ordinal)]);
    }

    /// <summary>Metadata keys of every type, top-level and nested, that the C# text declares.</summary>
    internal static IReadOnlyList<string> DeclaredTypes(string text) =>
        [.. CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot()
            .DescendantNodes().Where(IsType).Select(TypeKey).Distinct(StringComparer.Ordinal)];

    /// <summary>"Class.Method" for every method of every top-level class the C# text declares.
    /// Empty when the text has syntax errors or exceeds one million characters.</summary>
    internal static IReadOnlySet<string> DeclaredMethods(string text)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (text.Length > 1_000_000) return names;
        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));
        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)) return names;
        foreach (var type in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>()
                     .Where(c => c.Parent is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax))
            foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                names.Add(type.Identifier.ValueText + "." + method.Identifier.ValueText);
        return names;
    }

    sealed class FileDiff
    {
        public string? OldPath;
        public string? NewPath;
        public string? RenameFrom;
        public string? RenameTo;
        public bool IsNew;
        public bool IsDeleted;
        public bool IsBinary;
        public List<Hunk> Hunks = [];
    }

    sealed record Hunk(int OldStart, int OldCount, int NewStart, int NewCount, List<string> Lines);

    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeader();

    static List<FileDiff> ParseDiff(string diff)
    {
        var files = new List<FileDiff>();
        var lines = diff.Split('\n');
        FileDiff? cur = null;

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');

            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                cur = new FileDiff();
                (cur.OldPath, cur.NewPath) = ParseGitHeader(line["diff --git ".Length..]);
                files.Add(cur);
            }
            else if (line.StartsWith("--- ", StringComparison.Ordinal) && (cur is null || cur.Hunks.Count > 0))
            {
                cur = new FileDiff();
                files.Add(cur);
                cur.OldPath = ParseSidePath(line[4..], "a/");
                cur.IsNew = cur.OldPath is null;
            }
            else if (cur is null)
            {
                continue;
            }
            else if (line.StartsWith("--- ", StringComparison.Ordinal))
            {
                cur.OldPath = ParseSidePath(line[4..], "a/");
                cur.IsNew |= cur.OldPath is null;
            }
            else if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                cur.NewPath = ParseSidePath(line[4..], "b/");
                cur.IsDeleted |= cur.NewPath is null;
            }
            else if (line.StartsWith("new file mode", StringComparison.Ordinal))
                cur.IsNew = true;
            else if (line.StartsWith("deleted file mode", StringComparison.Ordinal))
                cur.IsDeleted = true;
            else if (line.StartsWith("rename from ", StringComparison.Ordinal))
                cur.RenameFrom = Unquote(line["rename from ".Length..]);
            else if (line.StartsWith("rename to ", StringComparison.Ordinal))
                cur.RenameTo = Unquote(line["rename to ".Length..]);
            else if (line.StartsWith("Binary files ", StringComparison.Ordinal) || line.StartsWith("GIT binary patch", StringComparison.Ordinal))
                cur.IsBinary = true;
            else if (line.StartsWith("@@ ", StringComparison.Ordinal) && HunkHeader().Match(line) is { Success: true } m)
            {
                var hunk = new Hunk(
                    int.Parse(m.Groups[1].Value),
                    m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : 1,
                    int.Parse(m.Groups[3].Value),
                    m.Groups[4].Success ? int.Parse(m.Groups[4].Value) : 1,
                    []);
                cur.Hunks.Add(hunk);
                i = ReadHunkBody(lines, i, hunk);
            }
        }

        return files;
    }

    /// <summary>Consumes body lines by the counts in the header, so content that looks like a header is never misread. Returns the index of the last consumed line.</summary>
    static int ReadHunkBody(string[] lines, int headerIndex, Hunk hunk)
    {
        var oldLeft = hunk.OldCount;
        var newLeft = hunk.NewCount;
        var i = headerIndex;

        while (i + 1 < lines.Length)
        {
            var next = lines[i + 1];
            if (next.StartsWith('\\'))
            {
                i++;
                continue;
            }
            if (oldLeft <= 0 && newLeft <= 0)
                break;

            var kind = next.Length > 0 ? next[0] : ' ';
            if (kind == ' ')
            {
                oldLeft--;
                newLeft--;
            }
            else if (kind == '-')
                oldLeft--;
            else if (kind == '+')
                newLeft--;
            else
                break;

            hunk.Lines.Add(kind + (next.Length > 0 ? next[1..] : ""));
            i++;
        }

        return i;
    }

    static (string? Old, string? New) ParseGitHeader(string rest)
    {
        var quotedSecond = rest.IndexOf(" \"b/", StringComparison.Ordinal);
        if (rest.StartsWith('"') || quotedSecond >= 0)
        {
            string first, second;
            if (rest[0] == '"')
            {
                var end = QuoteEnd(rest);
                first = Unquote(rest[..(end + 1)]);
                second = Unquote(rest[(end + 1)..].TrimStart());
            }
            else
            {
                first = rest[..quotedSecond];
                second = Unquote(rest[(quotedSecond + 1)..]);
            }
            return (StripPrefix(first, "a/"), StripPrefix(second, "b/"));
        }

        if (rest.StartsWith("a/", StringComparison.Ordinal))
        {
            var from = 0;
            int idx;
            while ((idx = rest.IndexOf(" b/", from, StringComparison.Ordinal)) >= 0)
            {
                if (rest[2..idx] == rest[(idx + 3)..])
                    return (rest[2..idx], rest[2..idx]);
                from = idx + 1;
            }

            var first = rest.IndexOf(" b/", StringComparison.Ordinal);
            if (first >= 0)
                return (rest[2..first], rest[(first + 3)..]);
        }
        return (null, null);
    }

    static string? ParseSidePath(string raw, string prefix)
    {
        var tab = raw.IndexOf('\t');
        if (tab >= 0)
            raw = raw[..tab];
        raw = Unquote(raw);
        if (raw == "/dev/null")
            return null;
        return StripPrefix(raw, prefix);
    }

    static string StripPrefix(string raw, string prefix) =>
        raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;

    static int QuoteEnd(string text)
    {
        for (var i = 1; i < text.Length; i++)
        {
            if (text[i] == '\\')
                i++;
            else if (text[i] == '"')
                return i;
        }
        return text.Length - 1;
    }

    /// <summary>Undoes git's path quoting: backslash escapes (\\, \", \t, \n and similar) and octal escapes that are UTF-8 bytes.</summary>
    static string Unquote(string path)
    {
        if (path.Length < 2 || path[0] != '"' || path[^1] != '"')
            return path;

        var bytes = new List<byte>();
        var inner = path[1..^1];
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\\' || i + 1 >= inner.Length)
            {
                var width = char.IsHighSurrogate(inner[i]) && i + 1 < inner.Length ? 2 : 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(inner.Substring(i, width)));
                i += width - 1;
                continue;
            }

            var next = inner[++i];
            if (next is >= '0' and <= '7')
            {
                var value = 0;
                var digits = 0;
                while (digits < 3 && i < inner.Length && inner[i] is >= '0' and <= '7')
                {
                    value = value * 8 + (inner[i] - '0');
                    i++;
                    digits++;
                }
                i--;
                bytes.Add((byte)value);
                continue;
            }

            bytes.Add(next switch
            {
                't' => (byte)'\t',
                'n' => (byte)'\n',
                'r' => (byte)'\r',
                'a' => 7,
                'b' => 8,
                'f' => 12,
                'v' => 11,
                _ => (byte)next,
            });
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }

    enum Kind { CSharp, Markdown, Other }

    static Kind Classify(string path) =>
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) ? Kind.CSharp
        : path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? Kind.Markdown
        : Kind.Other;

    static void Apply(FileDiff file, Func<string, string?> readCurrent, HashSet<ChangedMember> members, HashSet<string> others)
    {
        var oldPath = file.IsNew ? null : file.RenameFrom ?? file.OldPath;
        var newPath = file.IsDeleted ? null : file.RenameTo ?? file.NewPath;

        foreach (var path in new[] { oldPath, newPath })
            if (path is not null && (file.IsBinary || Classify(path) == Kind.Other))
                others.Add(path);

        if (file.IsBinary)
            return;

        var oldIsCs = oldPath is not null && Classify(oldPath) == Kind.CSharp;
        var newIsCs = newPath is not null && Classify(newPath) == Kind.CSharp;
        var renamedAwayFromCs = oldIsCs && newPath is not null && !newIsCs;
        if (!oldIsCs && !newIsCs)
            return;
        if (file.Hunks.Count == 0 && !renamedAwayFromCs)
            return;

        var current = newPath is null ? null : readCurrent(newPath);
        if (newPath is not null && current is null)
        {
            // The diff does not delete this file, so a missing current text cannot be attributed: report the path instead.
            if (newIsCs)
                others.Add(newPath);
            return;
        }

        if (renamedAwayFromCs)
        {
            // The C# types of the old file are gone; the text now at the new path holds the old content.
            MarkAllTypes(file.Hunks.Count > 0 ? Reconstruct(file.Hunks, current).BaseText : current!, members);
            return;
        }

        var (baseText, oldChanged, newChanged) = Reconstruct(file.Hunks, current);

        var fromCurrent = new HashSet<ChangedMember>();
        var currentHasErrors = current is not null && Attribute(current, newChanged, fromCurrent);
        members.UnionWith(fromCurrent);
        if (!oldIsCs)
            return;

        var fromBase = new HashSet<ChangedMember>();
        Attribute(baseText, oldChanged, fromBase);
        // A current text with syntax errors marks its types whole, which subsumes base members of those same types.
        if (currentHasErrors)
            fromBase.RemoveWhere(m => fromCurrent.Any(c => c.Type == m.Type));
        members.UnionWith(fromBase);
    }

    static void MarkAllTypes(string text, HashSet<ChangedMember> into)
    {
        var root = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
        foreach (var type in root.DescendantNodes().Where(IsType))
            into.Add(new ChangedMember(TypeKey(type), WholeType));
    }

    /// <summary>
    /// Rebuilds the pre-change text by replacing each hunk's new-side range in the current text with its old-side lines.
    /// Without current text the hunks are placed at their old line numbers over blank padding.
    /// Returns the base text, the changed old-side line numbers (1-based in the base text) and the changed new-side line numbers.
    /// </summary>
    static (string BaseText, List<int> OldChanged, List<int> NewChanged) Reconstruct(List<Hunk> hunks, string? current)
    {
        var baseLines = new List<string>();
        var oldChanged = new List<int>();
        var newChanged = new List<int>();
        var currentLines = current?.Split('\n');
        var c = 0;

        foreach (var h in hunks)
        {
            if (currentLines is not null)
            {
                var start = Math.Clamp(h.NewCount == 0 ? h.NewStart : h.NewStart - 1, c, currentLines.Length);
                for (; c < start; c++)
                    baseLines.Add(currentLines[c]);
                c = Math.Min(currentLines.Length, start + h.NewCount);
            }
            else
            {
                var target = h.OldCount == 0 ? h.OldStart : h.OldStart - 1;
                while (baseLines.Count < target)
                    baseLines.Add("");
            }

            var newLine = h.NewStart;
            foreach (var l in h.Lines)
            {
                switch (l[0])
                {
                    case ' ':
                        baseLines.Add(l[1..]);
                        newLine++;
                        break;
                    case '-':
                        baseLines.Add(l[1..]);
                        oldChanged.Add(baseLines.Count);
                        break;
                    case '+':
                        newChanged.Add(newLine++);
                        break;
                }
            }
        }

        if (currentLines is not null)
            for (; c < currentLines.Length; c++)
                baseLines.Add(currentLines[c]);

        return (string.Join('\n', baseLines), oldChanged, newChanged);
    }

    /// <summary>Returns true when the text has syntax errors and every declared type was marked whole.</summary>
    static bool Attribute(string text, List<int> changedLines, HashSet<ChangedMember> into)
    {
        if (changedLines.Count == 0)
            return false;

        var tree = CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview));
        var root = tree.GetRoot();

        if (tree.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            foreach (var type in root.DescendantNodes().Where(IsType))
                into.Add(new ChangedMember(TypeKey(type), WholeType));
            return true;
        }

        var memberNodes = root.DescendantNodes()
            .OfType<MemberDeclarationSyntax>()
            .Where(m => !IsType(m) && m.Parent is BaseTypeDeclarationSyntax)
            .ToList();
        var typeNodes = root.DescendantNodes().Where(IsType).ToList();
        var globalStatements = root.DescendantNodes().OfType<GlobalStatementSyntax>().ToList();
        var sourceText = tree.GetText();

        foreach (var number in changedLines.Distinct())
        {
            if (number < 1 || number > sourceText.Lines.Count)
                continue;

            var span = sourceText.Lines[number - 1].Span;
            var end = Math.Max(span.End, span.Start + 1);

            foreach (var member in memberNodes.Where(m => m.Span.Start < end && m.Span.End > span.Start))
            {
                var owner = TypeKey(member.Parent!);
                foreach (var (name, optional) in MemberNames(member))
                    into.Add(new ChangedMember(owner, name, optional));
            }

            // Top-level statements compile into the generated Program entry point in the global namespace.
            if (globalStatements.Any(g => g.Span.Start < end && g.Span.End > span.Start))
                into.Add(new ChangedMember("Program", WholeType));

            if (span.Length == 0)
                continue;

            foreach (var token in root.DescendantTokens(span).Where(t => t.Span.Start < span.End && t.Span.End > span.Start))
            {
                var type = OwningType(token);
                if (type is not null)
                    into.Add(new ChangedMember(TypeKey(type), WholeType));
            }

            // Code under an inactive #if parses as disabled text, so no member or token covers it: the type is the finest attribution.
            foreach (var trivia in root.DescendantTrivia(span).Where(t => IsPreprocessorTrivia(t) && t.Span.Start < span.End && t.Span.End > span.Start))
            {
                if (memberNodes.Any(m => m.Span.Contains(trivia.SpanStart)))
                    continue;
                var owner = typeNodes.Where(t => t.Span.Contains(trivia.SpanStart)).OrderByDescending(t => t.SpanStart).FirstOrDefault();
                if (owner is not null)
                    into.Add(new ChangedMember(TypeKey(owner), WholeType));
            }
        }

        return false;
    }

    static bool IsPreprocessorTrivia(SyntaxTrivia t) =>
        t.Kind() is SyntaxKind.DisabledTextTrivia or SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia
            or SyntaxKind.ElseDirectiveTrivia or SyntaxKind.EndIfDirectiveTrivia;

    static bool IsType(SyntaxNode n) => n is BaseTypeDeclarationSyntax or DelegateDeclarationSyntax;

    /// <summary>The type whose own text (header, braces, parameter list) holds the token, or null when a member or non-type code holds it.</summary>
    static SyntaxNode? OwningType(SyntaxToken token)
    {
        for (var n = token.Parent; n is not null; n = n.Parent)
        {
            if (IsType(n))
                return n;
            if (n is MemberDeclarationSyntax && n.Parent is BaseTypeDeclarationSyntax)
                return null;
        }
        return null;
    }

    /// <summary>Metadata names a member declaration compiles to. Optional names are companions not written in the
    /// syntax (an accessor the property does not declare, constructors that run an initializer): the selector skips
    /// one the map lacks instead of widening to the whole type.</summary>
    static IEnumerable<(string Name, bool Optional)> MemberNames(MemberDeclarationSyntax member)
    {
        switch (member)
        {
            case MethodDeclarationSyntax method:
                yield return (method.Identifier.ValueText, false);
                break;
            case ConstructorDeclarationSyntax ctor:
                yield return (ctor.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor", false);
                break;
            case DestructorDeclarationSyntax:
                yield return ("Finalize", false);
                break;
            case PropertyDeclarationSyntax property:
                foreach (var accessor in Accessors(property, "_" + property.Identifier.ValueText))
                    yield return accessor;
                if (property.Initializer is not null)
                {
                    yield return (".ctor", true);
                    yield return (".cctor", true);
                }
                break;
            case IndexerDeclarationSyntax indexer:
                foreach (var accessor in Accessors(indexer, "_Item"))
                    yield return accessor;
                break;
            case FieldDeclarationSyntax field when field.Modifiers.Any(SyntaxKind.ConstKeyword):
                // Constant values are inlined at every use site, so no reference to the field remains.
                yield return (WholeType, false);
                break;
            case BaseFieldDeclarationSyntax { Declaration: { } declaration } and (FieldDeclarationSyntax or EventFieldDeclarationSyntax):
                foreach (var variable in declaration.Variables)
                    yield return (variable.Identifier.ValueText, false);
                yield return (".ctor", true);
                yield return (".cctor", true);
                break;
            default:
                yield return (WholeType, false);
                break;
        }
    }

    /// <summary>get_ and set_ names; an accessor the declaration does not write (an expression body has only a getter) is optional.</summary>
    static IEnumerable<(string Name, bool Optional)> Accessors(BasePropertyDeclarationSyntax property, string suffix)
    {
        var accessors = property.AccessorList?.Accessors;
        var hasGet = accessors is null || accessors.Value.Any(a => a.IsKind(SyntaxKind.GetAccessorDeclaration));
        var hasSet = accessors is not null && accessors.Value.Any(a => a.Kind() is SyntaxKind.SetAccessorDeclaration or SyntaxKind.InitAccessorDeclaration);
        yield return ("get" + suffix, !hasGet);
        yield return ("set" + suffix, !hasSet);
    }

    /// <summary>Metadata type name: namespace, nested types joined by '+', generic arity as "`N" on the declaring type.</summary>
    static string TypeKey(SyntaxNode type)
    {
        var types = new List<string>();
        var namespaces = new List<string>();

        for (var n = type; n is not null; n = n.Parent)
        {
            switch (n)
            {
                case BaseTypeDeclarationSyntax t:
                    types.Insert(0, t.Identifier.ValueText + Arity((t as TypeDeclarationSyntax)?.TypeParameterList));
                    break;
                case DelegateDeclarationSyntax d:
                    types.Insert(0, d.Identifier.ValueText + Arity(d.TypeParameterList));
                    break;
                case BaseNamespaceDeclarationSyntax ns:
                    namespaces.Insert(0, ns.Name.ToString());
                    break;
            }
        }

        var name = string.Join('+', types);
        return namespaces.Count == 0 ? name : string.Join('.', namespaces) + "." + name;
    }

    static string Arity(TypeParameterListSyntax? list) =>
        list is { Parameters.Count: > 0 } ? "`" + list.Parameters.Count : "";
}
