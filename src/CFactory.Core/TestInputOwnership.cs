using System.Diagnostics;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core;

/// <summary>Normalized worktree-relative evaluated compile inputs. Test ownership wins over production ownership.</summary>
public sealed record TestInputOwnership(IReadOnlySet<string> TestFiles, IReadOnlySet<string> ProductionFiles, string? Limitation = null)
{
    /// <summary>Complete evaluated graph, or null when project ownership is unavailable.</summary>
    public EvaluatedProjectGraph? Projects { get; init; }

    /// <summary>A potential test project's imports were not evaluated; ownership remains unknown.</summary>
    public bool MissingTestImports { get; init; }
}

/// <summary>Worktree-relative configured roots and evaluated projects, including referenced dependencies.</summary>
public sealed record EvaluatedProjectGraph(IReadOnlySet<string> Roots, IReadOnlyDictionary<string, EvaluatedProject> Projects)
{
    public bool CanDispatchProjects { get; init; }
}

public sealed record EvaluatedProject(bool IsTestProject, IReadOnlySet<string> CompileFiles, IReadOnlySet<string> ProjectReferences);

public interface ITestInputResolver
{
    Task<TestInputOwnership> ResolveAsync(string root, VerifyCommand command, CancellationToken ct);
}

/// <summary>Reads evaluated SDK inputs, not directory conventions or C# method-body syntax. No build targets run.</summary>
public sealed class EvaluatedTestInputResolver(ICommandRunner runner) : ITestInputResolver
{
    private static readonly StringComparer Paths = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool IsTestPackage(string name) => name.Equals("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("xunit", StringComparison.OrdinalIgnoreCase) || name.StartsWith("NUnit", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("MSTest", StringComparison.OrdinalIgnoreCase) || name.Equals("Microsoft.Testing.Platform", StringComparison.OrdinalIgnoreCase);

    public async Task<TestInputOwnership> ResolveAsync(string root, VerifyCommand command, CancellationToken ct)
    {
        var tests = new HashSet<string>(Paths);
        var production = new HashSet<string>(Paths);
        TestInputOwnership Unknown(string reason) => new(new HashSet<string>(Paths), new HashSet<string>(Paths), reason);
        var clock = Stopwatch.StartNew();
        var bytes = 0;
        try
        {
            var target = TaskTestSelection.Target(command)!;
            string Contained(string path, string relativeTo)
            {
                var full = Path.GetFullPath(path.Replace('\\', Path.DirectorySeparatorChar), relativeTo);
                var relative = Path.GetRelativePath(root, full);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    throw new InvalidDataException("Compile/project input is outside the task worktree.");
                // Never evaluate projects or exempt source through reparse-point aliases.
                var current = Path.GetFullPath(root);
                foreach (var part in relative.Split(Path.DirectorySeparatorChar))
                {
                    current = Path.Combine(current, part);
                    if (File.Exists(current) || Directory.Exists(current))
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException("Compile/project input uses a reparse point.");
                }
                return full;
            }
            bool standalone = true;
            bool SupportedBuildFile(string path, bool projectFile)
            {
                using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
                var xml = XDocument.Load(reader);
                // A standalone project does not receive solution global properties. Do not
                // reinterpret conditional/dynamic user build definitions on this new route.
                if (xml.Descendants().Any(e => e.Attributes().Any(a => a.Name.LocalName == "Condition" || a.Value.Contains("$(")) ||
                    (!e.HasElements && e.Value.Contains("$(")))) standalone = false;
                if (projectFile && (string?)xml.Root?.Attribute("Sdk") is not ("Microsoft.NET.Sdk" or "Microsoft.NET.Sdk.Web")) return false;
                return !xml.Descendants().Any(e => e.Name.LocalName is "Target" or "Import" or
                    "DirectoryBuildPropsPath" or "DirectoryBuildTargetsPath" or "CustomBeforeMicrosoftCommonTargets" or "CustomAfterMicrosoftCommonTargets");
            }
            var fullTarget = Contained(target, root);
            var explicitProject = target.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
            var pending = new Queue<string>();
            if (explicitProject) pending.Enqueue(fullTarget);
            else if (target.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                using var reader = XmlReader.Create(fullTarget, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 1_000_000 });
                var solution = XDocument.Load(reader);
                standalone = solution.Root?.Name == "Solution" && !solution.Root.HasAttributes && solution.Descendants().Skip(1).All(e =>
                    (e.Name == "Folder" || e.Name == "Project") && e.Attributes().Count() == 1 &&
                    e.Attribute(e.Name == "Folder" ? "Name" : "Path") is not null && (e.Name != "Project" || !e.HasElements));
                for (var dir = new DirectoryInfo(Path.GetDirectoryName(fullTarget)!); dir is not null; dir = dir.Parent)
                    if (new[] { "Directory.Solution.props", "Directory.Solution.targets" }.Any(n => File.Exists(Path.Combine(dir.FullName, n)))) standalone = false;
                foreach (var prefix in new[] { "before.", "after." })
                    if (File.Exists(Path.Combine(Path.GetDirectoryName(fullTarget)!, prefix + Path.GetFileName(fullTarget) + ".targets"))) standalone = false;
                foreach (var project in solution.Descendants().Where(e => e.Name.LocalName == "Project"))
                {
                    var path = (string?)project.Attribute("Path") ?? throw new InvalidDataException("Missing solution project path.");
                    if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return Unknown("Unsupported solution project type.");
                    pending.Enqueue(Contained(path, Path.GetDirectoryName(fullTarget)!));
                }
            }
            else return Unknown("Evaluated input ownership is unavailable for this solution format.");
            if (pending.Count == 0) return Unknown("No projects found for input ownership.");
            string Relative(string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
            var roots = new HashSet<string>(pending.Select(Relative), Paths);
            var projects = new Dictionary<string, EvaluatedProject>(Paths);
            var visited = new HashSet<string>(Paths);
            while (pending.TryDequeue(out var project))
            {
                if (!visited.Add(project)) continue;
                if (visited.Count > 32 || clock.Elapsed > TimeSpan.FromSeconds(30)) return Unknown("Evaluated input ownership exceeded its project/time bound.");
                if (!File.Exists(project)) return Unknown("An evaluated project is missing.");
                if (!SupportedBuildFile(project, true)) return Unknown("Custom project build/input transformations are unsupported for ownership.");
                for (var directory = Path.GetDirectoryName(project)!; ; directory = Path.GetDirectoryName(directory)!)
                {
                    foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets" })
                    {
                        var buildFile = Path.Combine(directory, name);
                        if (File.Exists(buildFile) && !SupportedBuildFile(Contained(buildFile, root), false))
                            return Unknown("Custom directory build/input transformations are unsupported for ownership.");
                    }
                    if (Paths.Equals(directory, Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar))) break;
                }
                var args = new List<string> { "msbuild", project, "--nologo", "-nodeReuse:false", "-p:UseSharedCompilation=false", "-getProperty:IsTestProject,IsTestingPlatformApplication,TargetFramework,TargetFrameworks,MSBuildProjectFullPath,DirectoryBuildPropsPath,DirectoryBuildTargetsPath", "-getItem:Compile,ProjectReference,PackageReference" };
                for (var i = 2; i < command.Args.Count; i++)
                {
                    if (command.Args[i] is "-c" or "--configuration") args.Add("-p:Configuration=" + command.Args[++i]);
                    else if (command.Args[i] is "-f" or "--framework") args.Add("-p:TargetFramework=" + command.Args[++i]);
                }
                var output = new System.Text.StringBuilder();
                var overflow = false;
                var request = new CommandRequest(command.Command, args, root, TimeSpan.FromSeconds(Math.Max(1, 30 - clock.Elapsed.TotalSeconds)),
                    command.Env.ToDictionary(p => p.Key, p => Environment.ExpandEnvironmentVariables(p.Value)));
                var result = await runner.RunAsync(request, line =>
                {
                    bytes += line.Length;
                    if (output.Length + line.Length > 2_000_000 || bytes > 16_000_000) overflow = true;
                    else output.AppendLine(line);
                    return Task.CompletedTask;
                }, ct);
                if (overflow || result.ExitCode != 0 || result.TimedOut) return Unknown("Evaluated input ownership was unavailable or exceeded its output/time bound.");
                using var json = JsonDocument.Parse(output.ToString());
                var properties = json.RootElement.GetProperty("Properties");
                string Property(string name) => properties.GetProperty(name).GetString() ?? "";
                if (!Paths.Equals(Contained(Property("MSBuildProjectFullPath"), root), project)) return Unknown("Evaluated project identity did not match.");
                if (Property("TargetFrameworks").Length != 0 &&
                    (!explicitProject || !Paths.Equals(project, fullTarget) || !command.Args.Any(a => a is "-f" or "--framework")))
                    return Unknown("Multi-target input ownership requires an explicit project/framework and unambiguous references.");
                if (Property("TargetFramework").Length == 0) return Unknown("Unsupported project framework for input ownership.");
                foreach (var property in new[] { "DirectoryBuildPropsPath", "DirectoryBuildTargetsPath" })
                    if (properties.TryGetProperty(property, out var value) && !string.IsNullOrEmpty(value.GetString()) &&
                        !SupportedBuildFile(Contained(value.GetString()!, Path.GetDirectoryName(project)!), false))
                        return Unknown("Custom imported build/input transformations are unsupported for ownership.");
                var items = json.RootElement.GetProperty("Items");
                var testProperty = Property("IsTestProject");
                var isTest = testProperty.Equals("true", StringComparison.OrdinalIgnoreCase) || Property("IsTestingPlatformApplication").Equals("true", StringComparison.OrdinalIgnoreCase) ||
                    (explicitProject && Paths.Equals(project, fullTarget));
                // Before restore an SDK test project can lack IsTestProject. Never call it production.
                if (!isTest && testProperty.Length == 0 && items.GetProperty("PackageReference").EnumerateArray().Any(p =>
                    IsTestPackage(p.GetProperty("Identity").GetString() ?? "")))
                    return Unknown("Potential test-project imports are not evaluated; restore/build before narrowing.") with { MissingTestImports = true };
                var compileFiles = new HashSet<string>(Paths);
                var references = new HashSet<string>(Paths);
                foreach (var item in items.GetProperty("Compile").EnumerateArray())
                {
                    var path = item.GetProperty("FullPath").GetString();
                    if (string.IsNullOrWhiteSpace(path)) return Unknown("Evaluated compile input path is missing.");
                    var full = Contained(path, Path.GetDirectoryName(project)!);
                    var file = Relative(full);
                    compileFiles.Add(file);
                    (isTest ? tests : production).Add(file);
                }
                foreach (var reference in items.GetProperty("ProjectReference").EnumerateArray())
                {
                    if (new[] { "AdditionalProperties", "SetTargetFramework", "SetConfiguration", "SetPlatform" }
                        .Any(name => reference.TryGetProperty(name, out var value) && !string.IsNullOrEmpty(value.GetString())) ||
                        (reference.TryGetProperty("GlobalPropertiesToRemove", out var removed) &&
                         (removed.GetString() ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries).Any(p => p != "WebPublishProfileFile")))
                        return Unknown("Reference-specific evaluation properties are unsupported for input ownership.");
                    var path = reference.GetProperty("FullPath").GetString();
                    if (string.IsNullOrWhiteSpace(path)) return Unknown("Evaluated project reference path is missing.");
                    if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) return Unknown("Unsupported referenced project type.");
                    var referencedProject = Contained(path, Path.GetDirectoryName(project)!);
                    references.Add(Relative(referencedProject));
                    pending.Enqueue(referencedProject);
                }
                projects.Add(Relative(project), new EvaluatedProject(isTest, compileFiles, references));
            }
            if (clock.Elapsed > TimeSpan.FromSeconds(30)) return Unknown("Evaluated input ownership exceeded its time bound.");
            production.ExceptWith(tests);
            return new(tests, production) { Projects = new EvaluatedProjectGraph(roots, projects) { CanDispatchProjects = !explicitProject && standalone } };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException or XmlException or JsonException or KeyNotFoundException or InvalidOperationException or CommandStartException)
        {
            return Unknown("Could not establish evaluated compile-input ownership.");
        }
    }
}
