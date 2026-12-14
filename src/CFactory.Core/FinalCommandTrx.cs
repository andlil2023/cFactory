using System.Xml;
using System.Xml.Linq;

namespace CFactory.Core;

/// <summary>Optional diagnostic channel. The command writes to this invocation's pre-created file;
/// it must never use the channel's availability or contents to decide its exit status.</summary>
internal sealed class FinalCommandTrx : IDisposable
{
    private const int MaxBytes = 4 * 1024 * 1024;
    private readonly FileStream input;
    private FinalCommandTrx(FileStream input) => this.input = input;
    internal string Path => input.Name;

    // Read from the same supported result as the method, never from a later workspace report.
    // These private hints are matched against the source map; no path from XML is opened.
    internal FinalTrxProducer? Producer { get; private set; }

    internal static FinalCommandTrx? TryCreate(string worktree, string? tempRoot = null)
    {
        string? ownedPath = null;
        try
        {
            var root = new DirectoryInfo(tempRoot ?? System.IO.Path.GetTempPath());
            var candidate = new DirectoryInfo(worktree);
            var relative = System.IO.Path.GetRelativePath(candidate.FullName, root.FullName);
            if (relative == "." || !(System.IO.Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar, StringComparison.Ordinal))) return null;
            if (HasLink(root) || HasLink(candidate)) return null;
            var path = System.IO.Path.Combine(root.FullName, $"cf-final-{Guid.NewGuid():N}.trx");
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.ReadWrite };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var creator = new FileStream(path, options);
            ownedPath = path;
            if (!OperatingSystem.IsWindows()) return new(creator);
            // Windows writers need not share write access. Open the read-only handle
            // while the creator still denies rename/delete; never release both handles.
            using (creator) return new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (ownedPath is not null) TryDelete(ownedPath);
            return null;
        }
    }

    private static bool HasLink(DirectoryInfo directory)
    {
        for (DirectoryInfo? d = directory; d is not null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }

    internal FinalCommandEvidence? ReadFailure()
    {
        try
        {
            var size = input.Length;
            if (size is 0 or > MaxBytes) return null;
            // Do not chase a growing file or reopen a path the command could have replaced.
            var bytes = new byte[(int)size];
            input.ReadExactly(bytes);
            if (input.Length != size) return null;
            using var snapshot = new MemoryStream(bytes, writable: false);
            using var xml = XmlReader.Create(snapshot, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null, MaxCharactersInDocument = MaxBytes });
            XNamespace ns = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
            var root = XDocument.Load(xml).Root;
            if (root?.Name != ns + "TestRun" || Only(root, ns + "Results") is not { } results) return null;
            var failed = results.Elements(ns + "UnitTestResult")
                .Where(e => (string?)e.Attribute("outcome") == "Failed").Take(2).ToArray();
            if (failed is not [var test]) return null;
            // The display name identifies the row for the implementer. Selection uses the
            // method in its test definition; a theory or custom display name is not a filter.
            var id = (string?)test.Attribute("testId");
            if (string.IsNullOrWhiteSpace(id) || Only(root, ns + "TestDefinitions") is not { } definitions ||
                definitions.Elements(ns + "UnitTest").Where(d =>
                    string.Equals((string?)d.Attribute("id"), id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() is not [var definition] ||
                Only(definition, ns + "TestMethod") is not { } method) return null;
            var qualified = ((string?)method.Attribute("className"))?.Split(',', 2);
            var fixture = qualified?[0].Trim();
            var member = (string?)method.Attribute("name");
            if (string.IsNullOrWhiteSpace(fixture) || string.IsNullOrWhiteSpace(member)) return null;
            var required = fixture + "." + member;
            if (required.Length > VerifyCommandCheck.MaxLineLength || required.IndexOfAny(['\n', '\r']) >= 0) return null;
            var name = (string?)test.Attribute("testName");
            var element = Only(Only(Only(test, ns + "Output"), ns + "ErrorInfo"), ns + "Message");
            if (element is null || element.HasElements) return null;
            var message = element.Value;
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\n', '\r']) >= 0 || string.IsNullOrWhiteSpace(message)) return null;
            var header = "Failed test (TRX): " + name;
            if (header.Length > VerifyCommandCheck.MaxLineLength) return null;
            var lines = new List<string> { header };
            using var reader = new StringReader(message);
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > VerifyCommandCheck.MaxLineLength || lines.Count == FinalCommandEvidence.MaxLines) return null;
                lines.Add(line);
            }
            Producer = new((string?)definition.Attribute("storage"), (string?)method.Attribute("codeBase"),
                qualified is [_, var assembly] ? assembly.Split(',', 2)[0].Trim() : null);
            return new FinalCommandEvidence(lines, true, [required]);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException) { return null; }
    }

    private static XElement? Only(XElement? parent, XName name) =>
        parent?.Elements(name).Take(2).ToArray() is [var one] ? one : null;

    public void Dispose()
    {
        var path = Path;
        input.Dispose();
        TryDelete(path);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* optional diagnostic only */ }
    }
}
