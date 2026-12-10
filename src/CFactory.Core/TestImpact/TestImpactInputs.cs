namespace CFactory.Core.TestImpact;

/// <summary>Helpers shared by the task-time test check and the changed-tests quick check, so both read the worktree the same way.</summary>
internal static class TestImpactInputs
{
    /// <summary>Reads current text of a repository-relative path, only inside the worktree; null when absent, unreadable or outside it.</summary>
    internal static Func<string, string?> ReadCurrent(string workingDirectory)
    {
        var worktree = Path.GetFullPath(workingDirectory);
        return relative =>
        {
            if (!RepositoryAssemblies.Contained(worktree, relative)) return null;
            try { return File.ReadAllText(Path.GetFullPath(relative, worktree)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        };
    }

    /// <summary>One image per simple name: the first path in ordinal order wins. Duplicates lists each path that lost, with the one kept.</summary>
    internal static (Dictionary<string, string> Dlls, List<(string Duplicate, string Kept)> Duplicates) TestAssembliesByName(ResolvedAssemblies resolved)
    {
        var dlls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new List<(string, string)>();
        foreach (var path in resolved.TestAssemblies)
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (dlls.TryGetValue(name, out var kept)) duplicates.Add((path, kept));
            else dlls[name] = path;
        }
        return (dlls, duplicates);
    }

    internal static ReferenceMap ReadMap(IEnumerable<string> tests, IEnumerable<string> production)
    {
        var streams = new List<FileStream>();
        try
        {
            var images = new List<AssemblyImage>();
            foreach (var (path, isTest) in tests.Select(p => (p, true)).Concat(production.Select(p => (p, false))))
            {
                var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                streams.Add(stream);
                images.Add(new AssemblyImage(Path.GetFileNameWithoutExtension(path), stream, isTest));
            }
            return ReferenceMapReader.Read(images);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            throw new StepFailedException("test-impact", $"Cannot read the built assemblies: {ex.Message}", failureKind: "tool failure");
        }
        finally
        {
            foreach (var stream in streams) stream.Dispose();
        }
    }

    /// <summary>Writes the run settings for the selected tests of one assembly and returns the runner arguments; TRX lands in
    /// the "results" subdirectory of <paramref name="dir"/>. The selection must not be empty: an empty filter would run everything.</summary>
    internal static async Task<string[]> WriteInvocationAsync(DirectoryInfo dir, string dll, IReadOnlyList<TestCase> selected,
        IReadOnlyList<TestCase> allInAssembly, string logPrefix, CancellationToken ct)
    {
        var settings = Path.Combine(dir.FullName, "task.runsettings");
        await File.WriteAllTextAsync(settings, SelectionFilter.RunSettings(SelectionFilter.Expression(selected, allInAssembly)), ct);
        var results = dir.CreateSubdirectory("results");
        return ["test", dll, "--nologo", "--settings", settings, "--results-directory", results.FullName, "--logger", $"trx;LogFilePrefix={logPrefix}"];
    }
}
