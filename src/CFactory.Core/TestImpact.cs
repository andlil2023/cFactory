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

    // Keep full rows in durable output. Review receives selected/changed fixtures and non-passes,
    // with an explicit omission count, instead of thousands of unrelated full-suite results.
    public TaskTestVerificationEvidence ForReview(IReadOnlyList<string> changed)
    {
        var fixtures = changed.Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Select(p => Path.GetFileNameWithoutExtension(p.Replace('\\', '/')).Split('.')[0])
            .Where(n => n.EndsWith("Tests", StringComparison.Ordinal)).Concat(Classes).Distinct().ToArray();
        var relevant = Results.Where(r => r.Outcome != SelectedTestOutcome.Passed ||
            fixtures.Any(f => r.Method.Contains("." + f + ".", StringComparison.Ordinal))).ToArray();
        return this with { Results = relevant, OmittedResults = OmittedResults + Results.Count - relevant.Length };
    }
}

/// <summary>A deterministic, task-local smoke selection; not a claim about transitive coverage.
/// The final candidate still has to pass the entire enrolled suite.</summary>
// Positive identification is deliberately lexical, not a C# semantic analysis.
internal enum FixtureIdentificationKind { Matching, Different, Unknown }
internal sealed record FixtureIdentification(FixtureIdentificationKind Kind, IReadOnlyList<string> Names);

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
            var names = new List<string>();
            for (var i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] is "record" or "struct" or "interface") return unknown;
                if (tokens[i] != "class") continue;
                if (i + 1 == tokens.Count || !IsIdentifier(tokens[i + 1])) return unknown;
                // Generic classes, primary constructors and malformed/constraint syntax are
                // outside this positive subset; never turn a constraint into a name.
                if (i + 2 >= tokens.Count || tokens[i + 2] is not ("{" or ":")) return unknown;
                if (tokens[i + 2] == ":")
                {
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
                names.Add(tokens[++i]);
            }
            if (names.Count == 0) return unknown;
            var inferred = Path.GetFileNameWithoutExtension(full).Split('.')[0];
            return new(names.Count == 1 && names[0] == inferred ? FixtureIdentificationKind.Matching : FixtureIdentificationKind.Different, names);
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

    internal static string[] Classes(string root, string project, IReadOnlyList<string> changed)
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
            var inTestScope = solution ? path.Split('/').Any(s => s.EndsWith(".Tests", StringComparison.Ordinal)) : path.StartsWith(prefix, StringComparison.Ordinal);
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
