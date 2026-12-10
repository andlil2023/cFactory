using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using CFactory.Core;
using CFactory.Core.TestImpact;

// Replays the test-impact selector against historical commits, and checks its recall with one injected fault.
// Runs builds and tests of the given repository's code: use it only on trusted local repositories.
//   replay <repo> <testAssemblyPattern> <commit>...
//   inject <repo> <testAssemblyPattern> <commit> <file> <oldText> <newText>
// Exit code 0 unless a step could not run.
try
{
    return args switch
    {
        ["replay", var repo, var pattern, .. { Length: > 0 } commits] => await Replay(Path.GetFullPath(repo), pattern, commits),
        ["inject", var repo, var pattern, var commit, var file, var oldText, var newText] =>
            await Inject(Path.GetFullPath(repo), pattern, commit, file, oldText, newText),
        _ => Usage(),
    };
}
catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
{
    Console.Error.WriteLine("tia-replay: " + ex.Message);
    return 2;
}

static int Usage()
{
    Console.Error.WriteLine("replay REPO TEST_ASSEMBLY_PATTERN COMMIT...\ninject REPO TEST_ASSEMBLY_PATTERN COMMIT FILE OLD_TEXT NEW_TEXT");
    return 2;
}

static async Task<int> Replay(string repo, string pattern, string[] commits)
{
    var exit = 0;
    foreach (var commit in commits)
    {
        var dir = NewTempDirectory();
        try
        {
            await Extract(repo, commit, dir);
            await Build(dir);
            var diff = (await Git(repo, "diff", commit + "^", commit)).Output;
            var (map, resolved) = ReadMap(dir, pattern);
            var read = ReadCurrent(dir);
            var started = Stopwatch.StartNew();
            var selection = TestSelector.Select(map, new SelectionRequest(ChangedMembers.From(diff, read), resolved.ProjectFiles, [], read, []));
            var tiers = new List<IReadOnlyList<TestCase>> { selection.Direct, selection.OneHop };
            tiers.AddRange(selection.Unmappable);
            var selected = tiers.SelectMany(t => t).Distinct().ToList();

            var verdict = "no related tests";
            if (selected.Count > 0)
            {
                var (failed, problem) = await RunSelected(dir, selected, map, resolved);
                verdict = problem ?? (failed.Count == 0 ? "pass" : "FAIL " + string.Join(", ", failed));
            }
            var percent = map.Tests.Count == 0 ? 0 : 100.0 * selected.Count / map.Tests.Count;
            var dh = map.Tests.Count == 0 ? 0 : 100.0 * (selection.Direct.Count + selection.OneHop.Count) / map.Tests.Count;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{commit} total={map.Tests.Count} direct={selection.Direct.Count} oneHop={selection.OneHop.Count} " +
                $"unmappable={selection.Unmappable.Sum(l => l.Count)} selected={selected.Count} ({percent:F1}%) dh={dh:F1}% " +
                $"selected-seconds={started.Elapsed.TotalSeconds:F1} {verdict}"));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{commit} could not run: {ex.Message}");
            exit = 1;
        }
        finally { Cleanup(dir); }
    }
    return exit;
}

static async Task<int> Inject(string repo, string pattern, string commit, string file, string oldText, string newText)
{
    var dir = NewTempDirectory();
    try
    {
        await Extract(repo, commit, dir);
        Require(await Git(dir, "init", "-q"), "git init");
        Require(await Git(dir, "add", "-A"), "git add");
        Require(await Git(dir, "-c", "user.name=tia", "-c", "user.email=tia@localhost", "commit", "-q", "-m", "base"), "git commit");
        var path = Path.Combine(dir, file);
        var text = File.ReadAllText(path);
        if (!text.Contains(oldText, StringComparison.Ordinal)) throw new InvalidOperationException($"{file} does not contain the old text.");
        File.WriteAllText(path, text.Replace(oldText, newText, StringComparison.Ordinal));
        var diff = (await Git(dir, "diff")).Output;
        await Build(dir);

        var (map, resolved) = ReadMap(dir, pattern);
        var read = ReadCurrent(dir);
        var selection = TestSelector.Select(map, new SelectionRequest(ChangedMembers.From(diff, read), resolved.ProjectFiles, [], read, []));
        var selected = selection.Direct.Concat(selection.OneHop).Concat(selection.Unmappable.SelectMany(l => l))
            .Select(t => t.FullyQualifiedName).ToHashSet(StringComparer.Ordinal);

        var failing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var dll in resolved.TestAssemblies)
        {
            var results = Directory.CreateDirectory(Path.Combine(dir, "trx-" + Path.GetFileNameWithoutExtension(dll)));
            var run = await RunProcess("dotnet", ["test", dll, "--nologo", "--results-directory", results.FullName, "--logger", "trx"], dir);
            if (run.TimedOut) Console.WriteLine($"{Path.GetFileName(dll)}: timed out");
            else if (run.ExitCode != 0 && results.GetFiles("*.trx", SearchOption.AllDirectories).Length == 0)
                Console.WriteLine($"{Path.GetFileName(dll)}: no results, exit {run.ExitCode}");
            foreach (var name in FailedTests(results)) failing.Add(name);
        }
        var inSelection = failing.Where(selected.Contains).ToList();
        var outside = failing.Where(n => !selected.Contains(n)).ToList();
        Console.WriteLine($"failing={failing.Count} selected={inSelection.Count} not-selected={outside.Count}");
        foreach (var n in inSelection) Console.WriteLine("  selected: " + n);
        foreach (var n in outside) Console.WriteLine("  not selected: " + n);
        return 0;
    }
    finally { Cleanup(dir); }
}

static string NewTempDirectory() => Directory.CreateTempSubdirectory("cf-tia-").FullName;

static void Cleanup(string dir)
{
    try { Directory.Delete(dir, recursive: true); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Console.Error.WriteLine($"tia-replay: could not delete {dir}"); }
}

static async Task Extract(string repo, string commit, string dir)
{
    var tar = Path.Combine(Path.GetTempPath(), "cf-tia-" + Guid.NewGuid().ToString("N") + ".tar");
    try
    {
        Require(await Git(repo, "archive", "--format=tar", "-o", tar, commit), $"git archive {commit}");
        Require(await RunProcess("tar", ["-xf", tar, "-C", dir], dir), "tar extract");
    }
    finally { File.Delete(tar); }
}

static async Task Build(string dir)
{
    var solution = Directory.GetFiles(dir, "*.slnx").Concat(Directory.GetFiles(dir, "*.sln")).Order().FirstOrDefault()
        ?? throw new InvalidOperationException("No solution file at the repository root.");
    // The audit is disabled only here: old commits predate later package pins, and this never changes the repository's own settings.
    Require(await RunProcess("dotnet", ["build", solution, "--nologo", "-p:NuGetAudit=false"], dir), "dotnet build");
}

static (ReferenceMap Map, ResolvedAssemblies Resolved) ReadMap(string dir, string pattern)
{
    var resolved = RepositoryAssemblies.Resolve(dir, [pattern]);
    if (resolved.UnmatchedPatterns.Count > 0) throw new InvalidOperationException($"No test assembly matches '{pattern}'.");
    foreach (var orphan in resolved.SkippedTestAssemblies) Console.Error.WriteLine("tia-replay: skipped test assembly with no project " + orphan);
    var streams = new List<FileStream>();
    try
    {
        var images = new List<AssemblyImage>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, isTest) in resolved.TestAssemblies.Select(p => (p, true)).Concat(resolved.ProductionAssemblies.Select(p => (p, false))))
        {
            if (!names.Add(Path.GetFileNameWithoutExtension(path)))
            {
                Console.Error.WriteLine("tia-replay: skipped duplicate assembly " + path);
                continue;
            }
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            streams.Add(stream);
            images.Add(new AssemblyImage(Path.GetFileNameWithoutExtension(path), stream, isTest));
        }
        return (ReferenceMapReader.Read(images), resolved);
    }
    finally { foreach (var s in streams) s.Dispose(); }
}

static Func<string, string?> ReadCurrent(string dir)
{
    var root = Path.GetFullPath(dir);
    return relative =>
    {
        var full = Path.GetFullPath(relative, root);
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full) ? File.ReadAllText(full) : null;
    };
}

static async Task<(IReadOnlyList<string> Failed, string? Problem)> RunSelected(string dir, List<TestCase> selected, ReferenceMap map, ResolvedAssemblies resolved)
{
    var failed = new SortedSet<string>(StringComparer.Ordinal);
    var dlls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var p in resolved.TestAssemblies) dlls.TryAdd(Path.GetFileNameWithoutExtension(p), p);
    var n = 0;
    foreach (var group in selected.GroupBy(t => t.Assembly, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
    {
        var work = Directory.CreateDirectory(Path.Combine(dir, "sel-" + ++n));
        var filter = SelectionFilter.Expression([.. group], map.Tests.Where(t => t.Assembly == group.Key).ToArray());
        var settings = Path.Combine(work.FullName, "sel.runsettings");
        File.WriteAllText(settings, SelectionFilter.RunSettings(filter));
        var results = Directory.CreateDirectory(Path.Combine(work.FullName, "results"));
        var run = await RunProcess("dotnet", ["test", dlls[group.Key], "--nologo", "--settings", settings,
            "--results-directory", results.FullName, "--logger", "trx"], dir);
        if (run.TimedOut) return ([], $"{group.Key}: timed out");
        foreach (var name in FailedTests(results)) failed.Add(name);
        if (run.ExitCode != 0 && failed.Count == 0) return ([], $"{group.Key}: runner failed, exit {run.ExitCode}");
        // A selected test that never reported would otherwise pass unnoticed.
        var reported = Outcomes(results).Select(o => o.Name).ToHashSet(StringComparer.Ordinal);
        if (group.FirstOrDefault(t => !reported.Contains(t.FullyQualifiedName)) is { } missing)
            return ([], $"{group.Key}: selected test {missing.FullyQualifiedName} is absent from the results");
    }
    return ([.. failed], null);
}

static IEnumerable<(string Name, string Outcome)> Outcomes(DirectoryInfo results)
{
    foreach (var file in results.GetFiles("*.trx", SearchOption.AllDirectories))
    {
        var doc = XDocument.Load(file.FullName);
        var methods = doc.Descendants().Where(e => e.Name.LocalName == "UnitTest")
            .ToDictionary(u => (string?)u.Attribute("id") ?? "", u => u.Descendants().First(e => e.Name.LocalName == "TestMethod"));
        foreach (var r in doc.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var id = (string?)r.Attribute("testId") ?? "";
            var name = methods.TryGetValue(id, out var m) ? (string?)m.Attribute("className") + "." + (string?)m.Attribute("name") : id;
            yield return (name, (string?)r.Attribute("outcome") ?? "");
        }
    }
}

static IEnumerable<string> FailedTests(DirectoryInfo results) => Outcomes(results).Where(o => o.Outcome == "Failed").Select(o => o.Name);

static void Require((int ExitCode, bool TimedOut, string Output) result, string what)
{
    if (result.TimedOut) throw new InvalidOperationException(what + " timed out");
    if (result.ExitCode != 0)
        throw new InvalidOperationException($"{what} failed (exit {result.ExitCode}): " +
            string.Join(" | ", result.Output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).TakeLast(5)));
}

static Task<(int ExitCode, bool TimedOut, string Output)> Git(string dir, params string[] arguments) =>
    RunProcess("git", ["-C", dir, .. arguments], dir);

// Every process, including each test assembly run, is limited to 15 minutes; on timeout its process tree is killed.
static async Task<(int ExitCode, bool TimedOut, string Output)> RunProcess(string file, IReadOnlyList<string> arguments, string dir)
{
    var info = new ProcessStartInfo(file) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var a in arguments) info.ArgumentList.Add(a);
    using var process = new Process { StartInfo = info };
    var output = new System.Text.StringBuilder();
    void Add(object _, DataReceivedEventArgs e) { if (e.Data is not null) lock (output) output.AppendLine(e.Data); }
    process.OutputDataReceived += Add;
    process.ErrorDataReceived += Add;
    process.Start();
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
    try
    {
        await process.WaitForExitAsync(cts.Token);
        process.WaitForExit(); // flush the output handlers
        return (process.ExitCode, false, output.ToString());
    }
    catch (OperationCanceledException)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
        return (-1, true, output.ToString());
    }
}
