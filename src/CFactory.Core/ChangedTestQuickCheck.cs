using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CFactory.Core;

internal static class ChangedTestQuickCheck
{
    internal static async Task<string?> ValidateAsync(string root, IReadOnlyList<QuickCheckEdit>? edits, CancellationToken ct)
    {
        if (edits is null || edits.Count > 128) return "complete worker edit provenance is unavailable.";
        if (edits.Count == 0) return "no files changed by this worker session.";
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var edit in edits)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(edit.Path) || edit.Path.Length > 1024 || edit.Path.Contains('\\') ||
                edit.Path.Split('/').Any(p => p.Length == 0 || p is "." or ".." || p.Contains(':')) || !paths.Add(edit.Path) ||
                !Regex.IsMatch(edit.Current ?? "", @"\A[0-9a-fA-F]{64}\z") ||
                edit.Original is not null && !Regex.IsMatch(edit.Original, @"\A[0-9a-fA-F]{64}\z"))
                return "invalid worker edit provenance.";
            try
            {
                var full = Path.GetFullPath(edit.Path, root);
                var relative = Path.GetRelativePath(Path.GetFullPath(root), full);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                    return "edited path escapes the worktree.";
                var current = Path.GetFullPath(root);
                foreach (var part in relative.Split(Path.DirectorySeparatorChar))
                {
                    current = Path.Combine(current, part);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        return "edited path uses a reparse point.";
                }
                if (new FileInfo(full).Length > 2 * 1024 * 1024) return "edited file exceeds the provenance limit.";
                var hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(full, ct)));
                if (!hash.Equals(edit.Current, StringComparison.OrdinalIgnoreCase)) return "edited content changed since the worker snapshot.";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return "edited file cannot be validated."; }
        }
        return null;
    }

    internal static async Task<(string? Filter, string? Reason)> SelectAsync(string root, string project,
        IReadOnlyList<QuickCheckEdit>? edits, ITestInputResolver resolver, CancellationToken ct)
    {
        var invalid = await ValidateAsync(root, edits, ct);
        if (invalid is not null) return (null, invalid);
        var changed = edits!.Where(e => !string.Equals(e.Original, e.Current, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (changed.Length == 0) return (null, "no net edits in this worker session.");
        // Metadata/config edits can change discovery or execution; never infer a class-only scope for them.
        if (changed.Any(e => !e.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) && !e.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
            return (null, "changed non-source inputs prevent safe class selection.");
        var ownership = await resolver.ResolveAsync(root, new VerifyCommand { Name = "changed-tests", Command = "dotnet",
            Args = ["test", project] }, ct);
        if (ownership.Limitation is not null) return (null, "compile ownership is unavailable: " + Bound(ownership.Limitation));
        var classes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var edit in changed.Where(e => e.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
        {
            if (!ownership.TestFiles.Contains(edit.Path))
            {
                if (ownership.ProductionFiles.Contains(edit.Path)) continue;
                return (null, "an edited C# file is not owned by the configured scope.");
            }
            var fixture = FixtureFileIdentification.Identify(root, edit.Path);
            var name = Path.GetFileNameWithoutExtension(edit.Path).Split('.')[0];
            if (fixture.Kind != FixtureIdentificationKind.Matching || !fixture.Namespaced ||
                !name.EndsWith("Tests", StringComparison.Ordinal) || fixture.QualifiedName is null ||
                !Regex.IsMatch(fixture.QualifiedName, @"\A[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)+\z"))
                return (null, "unsafe fixture identification: " + Bound(edit.Path));
            if (!fixture.CanUseClassFilter)
                return (null, "unsafe class filter for a fixture with nested declarations or unchecked partial parts: " + Bound(edit.Path));
            classes.Add(fixture.QualifiedName);
        }
        if (classes.Count == 0) return (null, "no safely identified changed test classes in the configured project.");
        // Include namespace identity: a same-named fixture in another namespace is not selected.
        var filter = string.Join('|', classes.Select(c => "FullyQualifiedName~" + c + "."));
        return filter.Length <= 2048 ? (filter, null) : (null, "changed class filter exceeds its bound.");
    }

    private static string Bound(string text) => text.Length <= 256 ? text : text[..256];
}
