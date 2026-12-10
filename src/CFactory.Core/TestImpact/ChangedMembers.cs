using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace CFactory.Core.TestImpact;

/// <summary>A member touched by a diff. Type is the metadata name used by <see cref="MemberNode.Type"/>; Member "*" means the whole type.</summary>
public sealed record ChangedMember(string Type, string Member);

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

        return new ChangeSet(
            [.. members.OrderBy(m => m.Type, StringComparer.Ordinal).ThenBy(m => m.Member, StringComparer.Ordinal)],
            [.. others.Order(StringComparer.Ordinal)]);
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
        return raw.StartsWith(prefix, StringComparison.Ordinal) ? raw[prefix.Length..] : raw;
    }

    static string Unquote(string path) =>
        path.Length >= 2 && path[0] == '"' && path[^1] == '"' ? path[1..^1] : path;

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

        var csPath = newPath ?? oldPath;
        if (file.IsBinary || file.Hunks.Count == 0 || csPath is null || Classify(csPath) != Kind.CSharp)
            return;

        var current = newPath is null ? null : readCurrent(newPath);
        var (baseText, oldChanged, newChanged) = Reconstruct(file.Hunks, current);

        // A current text with syntax errors already marks every type whole, which subsumes the base text's members.
        if (current is not null && Attribute(current, newChanged, members))
            return;
        Attribute(baseText, oldChanged, members);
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
                foreach (var name in MemberNames(member))
                    into.Add(new ChangedMember(owner, name));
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
        }

        return false;
    }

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

    static IEnumerable<string> MemberNames(MemberDeclarationSyntax member)
    {
        switch (member)
        {
            case MethodDeclarationSyntax method:
                yield return method.Identifier.ValueText;
                break;
            case ConstructorDeclarationSyntax ctor:
                yield return ctor.Modifiers.Any(SyntaxKind.StaticKeyword) ? ".cctor" : ".ctor";
                break;
            case DestructorDeclarationSyntax:
                yield return "Finalize";
                break;
            case PropertyDeclarationSyntax property:
                yield return "get_" + property.Identifier.ValueText;
                yield return "set_" + property.Identifier.ValueText;
                if (property.Initializer is not null)
                {
                    yield return ".ctor";
                    yield return ".cctor";
                }
                break;
            case IndexerDeclarationSyntax:
                yield return "get_Item";
                yield return "set_Item";
                break;
            case BaseFieldDeclarationSyntax { Declaration: { } declaration } and (FieldDeclarationSyntax or EventFieldDeclarationSyntax):
                foreach (var variable in declaration.Variables)
                    yield return variable.Identifier.ValueText;
                yield return ".ctor";
                yield return ".cctor";
                break;
            default:
                yield return WholeType;
                break;
        }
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
