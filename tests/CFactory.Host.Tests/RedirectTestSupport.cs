using System.Diagnostics;

namespace CFactory.Host.Tests;

/// <summary>Skip only when Windows explicitly denies symbolic-link creation for lack of privilege.</summary>
public sealed class SymbolicLinkFactAttribute : FactAttribute
{
    public SymbolicLinkFactAttribute() { if (RedirectTestSupport.SymbolicLinksUnavailable) Skip = RedirectTestSupport.SkipReason; }
}

public sealed class SymbolicLinkTheoryAttribute : TheoryAttribute
{
    public SymbolicLinkTheoryAttribute() { if (RedirectTestSupport.SymbolicLinksUnavailable) Skip = RedirectTestSupport.SkipReason; }
}

internal static class RedirectTestSupport
{
    internal const string SkipReason = "Windows symbolic-link privilege unavailable; run these security tests with Developer Mode or appropriate privilege.";
    internal static bool SymbolicLinksUnavailable { get; } = ProbeSymbolicLinks();

    private static bool ProbeSymbolicLinks()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var root = Path.Combine(Path.GetTempPath(), "cfactory-link-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var target = Path.Combine(root, "target");
            File.WriteAllText(target, "probe");
            try { File.CreateSymbolicLink(Path.Combine(root, "link"), target); }
            catch (IOException ex) when ((ex.HResult & 0xffff) == 1314) { return true; }
            return false;
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // Remove directory redirects before their targets, without ever traversing a redirect.
    internal static void DeleteTree(string root)
    {
        void RemoveRedirects(string directory)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) == 0) continue;
                if ((attributes & FileAttributes.ReparsePoint) != 0) Directory.Delete(entry);
                else RemoveRedirects(entry);
            }
        }
        RemoveRedirects(root);
        Directory.Delete(root, recursive: true);
    }

    internal static void CreateDirectoryRedirect(string path, string target, bool junction)
    {
        if (!junction) { Directory.CreateSymbolicLink(path, target); return; }
        var start = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            Arguments = $"/c mklink /J \"{path}\" \"{target}\""
        };
        using var process = Process.Start(start) ?? throw new IOException("Could not start junction creation.");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new IOException($"Junction creation failed: {output} {error}");
    }
}
