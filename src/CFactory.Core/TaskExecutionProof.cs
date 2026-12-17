using CFactory.Core.TestImpact;

namespace CFactory.Core;

/// <summary>Matches explicit execution requests to this pass's observed rows, never to command success.</summary>
internal static class TaskExecutionProof
{
    internal static string? ProjectForBinary(IReadOnlyDictionary<string, string> projects, string worktree, string? binary)
    {
        if (string.IsNullOrEmpty(binary) || !Path.IsPathFullyQualified(binary) ||
            !binary.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || !RepositoryAssemblies.Contained(worktree, binary)) return null;
        var name = Path.GetFileNameWithoutExtension(binary);
        var path = Path.GetRelativePath(worktree, binary).Replace('\\', '/');
        if (path.StartsWith("../", StringComparison.Ordinal) || path.Contains(':')) return null;
        var owners = projects.Where(p => p.Value == name && path.StartsWith(DirectoryOf(p.Key), StringComparison.Ordinal))
            .Select(p => p.Key).Take(2).ToArray();
        return owners.Length == 1 ? owners[0] : null;
    }

    internal static (string? Project, string[] Types) Fixture(string file, IEnumerable<string> projects, Func<string, string?> read)
    {
        var owners = projects.Where(p => file.StartsWith(DirectoryOf(p), StringComparison.Ordinal))
            .GroupBy(p => DirectoryOf(p).Length).MaxBy(g => g.Key)?.Take(2).ToArray();
        return (owners is { Length: 1 } ? owners[0] : null,
            read(file) is { } source ? ChangedMembers.DeclaredTypes(source).ToArray() : []);
    }

    private static string DirectoryOf(string path) => path[..(path.LastIndexOf('/') + 1)];

    internal static string? Missing(TaskEvidence evidence, IReadOnlyList<SelectedTestActual> rows, string worktree)
    {
        foreach (var method in evidence.RequiredTests ?? [])
        {
            var group = rows.Where(r => r.Method == method).ToArray();
            if (group.Any(r => r.Project is null) || group.Select(r => r.Project).Distinct().Count() != 1 || !Passed(group)) return method;
        }
        foreach (var request in evidence.RequiredCases ?? [])
        {
            var group = rows.Where(r => r.Project == request.Project && r.Method == request.Method &&
                (request.CaseName is null || r.TestName == request.CaseName));
            if (!Passed(group))
                return $"{request.Project}: {request.Method}" + (request.CaseName is { } row ? $" ({row})" : "");
        }
        if (evidence.FixtureFiles is not { Count: > 0 }) return null;
        var projects = RepositoryAssemblies.Resolve(worktree, []).ProjectFiles;
        var read = TestImpactInputs.ReadCurrent(worktree);
        foreach (var file in evidence.FixtureFiles)
        {
            var (owner, types) = Fixture(file, projects, read);
            if (owner is null) return file;
            var projectRows = rows.Where(r => r.Project == owner).ToArray();
            if (!Passed(projectRows.Where(r => types.Any(t => r.Method.StartsWith(t + ".", StringComparison.Ordinal))))) return file;
            // Impact selection already checks every selected fixture method. For a configured
            // invocation, read the producing assembly inventory to detect a filter omitting a method.
            foreach (var binaryRows in projectRows.Where(r => r.CodeBase is not null).GroupBy(r => r.CodeBase!))
            {
                var methods = TestImpactInputs.ReadMap([binaryRows.Key], []).Tests.Where(t => types.Contains(t.FixtureType))
                    .Select(t => t.FullyQualifiedName).Distinct(StringComparer.Ordinal).ToArray();
                if (methods.Length == 0) return file;
                if (methods.FirstOrDefault(m => !Passed(binaryRows.Where(r => r.Method == m))) is { } missing)
                    return $"{file}: {missing}";
            }
        }
        return null;
    }

    // A duplicated display name within the same invocation does not identify a unique theory row.
    // Repeated rows from distinct commands/framework reports are kept separately.
    internal static IEnumerable<SelectedTestActual> MarkAmbiguousRows(IEnumerable<SelectedTestActual> rows) =>
        rows.GroupBy(r => (r.Method, r.TestName, r.CodeBase)).SelectMany(g => g.Count() == 1 ? g :
            g.Select(r => r.Outcome == SelectedTestOutcome.Passed ? r with { Outcome = SelectedTestOutcome.VerificationError } : r));

    private static bool Passed(IEnumerable<SelectedTestActual> rows)
    {
        var observed = rows.ToArray();
        return observed.Length > 0 && observed.All(r => r.Outcome == SelectedTestOutcome.Passed);
    }
}
