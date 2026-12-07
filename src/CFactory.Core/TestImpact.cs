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
