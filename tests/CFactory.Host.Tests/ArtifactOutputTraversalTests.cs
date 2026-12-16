using CFactory.Core;

namespace CFactory.Host.Tests;

public sealed class ArtifactOutputTraversalTests
{
    [Fact]
    public void DeliversOnlyEligibleNamesAndProtectionDoesNotChangeEligibility()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(Path.Combine(tree.Root, "nested"));
        File.WriteAllText(Path.Combine(tree.Root, "nested", "good.txt"), "good");
        File.WriteAllText(Path.Combine(tree.Root, "nested", "protected.txt"), "protected");
        var policy = Policy("nested/*.txt", ["nested/protected.txt"], ["nested/protected.txt"]);
        var received = new List<string>();
        Assert.True(ArtifactOutputTraversal.Traverse(tree.Root, policy, (name, _) => received.Add(name)));
        Assert.Contains("nested/good.txt", received);
        Assert.Contains("nested/protected.txt", received);

        File.WriteAllText(Path.Combine(tree.Root, "nested", "bad.bin"), "bad");
        var protectedButIneligible = Policy("nested/*", ["nested/protected.txt", "nested/bad.bin"]);
        var ineligibleDelivered = new List<string>();
        Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, protectedButIneligible, (name, _) => ineligibleDelivered.Add(name)));
        Assert.DoesNotContain("nested/bad.bin", ineligibleDelivered);
    }

    [Fact]
    public void RejectsUnsafeNamesDeniedDestinationsAndCaseInsensitiveLeafCollisions()
    {
        if (!OperatingSystem.IsWindows()) return;
        using (var tree = new TempTree())
        {
            File.WriteAllText(Path.Combine(tree.Root, "denied.txt"), "x");
            Assert.ThrowsAny<Exception>(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("allowed/*.txt"), (_, _) => { }));
        }
        using (var tree = new TempTree())
        {
            Directory.CreateDirectory(Path.Combine(tree.Root, ".git"));
            File.WriteAllText(Path.Combine(tree.Root, ".git", "payload.txt"), "x");
            var delivered = new List<string>();
            Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("**/*.txt"), (name, _) => delivered.Add(name)));
            Assert.DoesNotContain(".git/payload.txt", delivered);
        }
        using (var tree = new TempTree(caseSensitive: true))
        {
            File.WriteAllText(Path.Combine(tree.Root, "one.txt"), "1");
            File.WriteAllText(Path.Combine(tree.Root, "ONE.TXT"), "2");
            var ex = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("*.txt"), (_, _) => { }));
            Assert.Contains("collision", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void RejectsCaseInsensitiveDirectoryComponentCollision()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree(caseSensitive: true);
        Directory.CreateDirectory(Path.Combine(tree.Root, "Alpha"));
        Directory.CreateDirectory(Path.Combine(tree.Root, "alpha"));
        File.WriteAllText(Path.Combine(tree.Root, "Alpha", "first.txt"), "1");
        File.WriteAllText(Path.Combine(tree.Root, "alpha", "second.txt"), "2");
        var ex = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("**/*.txt"), (_, _) => { }));
        Assert.Contains("collision", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LaterRejectionMakesEarlierDeliveryProvisional()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        File.WriteAllText(Path.Combine(tree.Root, "a.txt"), "a");
        File.WriteAllText(Path.Combine(tree.Root, "b.txt"), "b");
        var seen = new List<string>();
        var mutationCompleted = false;
        var traversalFailure = Record.Exception(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("*.txt"), (name, _) =>
        {
            seen.Add(name);
            var pending = Path.Combine(tree.Root, name == "a.txt" ? "b.txt" : "a.txt");
            File.Delete(pending);
            Assert.False(File.Exists(pending));
            mutationCompleted = true;
        }));
        Assert.True(mutationCompleted, "The callback must complete its fixture mutation before traversal continues.");
        var openFailure = Assert.IsType<IOException>(traversalFailure);
        Assert.Contains("Unable to open artifact child", openFailure.Message, StringComparison.Ordinal);
        // NtCreateFile reports STATUS_OBJECT_NAME_NOT_FOUND when the snapshotted child
        // was removed by the completed callback before the walker opened it.
        Assert.Contains("NTSTATUS 0xC0000034", openFailure.Message, StringComparison.Ordinal);
        Assert.Single(seen);
    }

    private static ArtifactPolicySnapshot Policy(string destination, List<string>? protectedPaths = null, List<string>? baselineInputs = null) =>
        ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig
        {
            Enabled = true,
            Projects = new Dictionary<string, ArtifactProject> { ["p"] = new() { Project = "p.csproj", BaselineInputs = baselineInputs ?? [] } },
            AllowedExtensions = [".txt"], AllowedDestinations = [destination],
            ProtectedPaths = protectedPaths ?? ["never"]
        });

    private sealed class TempTree : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "artifact-output-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(_base, "root");
        public TempTree(bool caseSensitive = false)
        {
            try
            {
                Directory.CreateDirectory(Root);
                if (caseSensitive)
                {
                    // Windows per-directory case sensitivity is required for distinct spellings.
                    using var handle = OpenDirectoryHandle(Root);
                    if (!SetCaseSensitive(handle)) throw new IOException("Unable to enable case-sensitive fixture directory.");
                }
            }
            catch
            {
                // The caller cannot dispose a fixture whose constructor failed. Remove the
                // partially-created tree while preserving the original setup exception.
                try { Directory.Delete(_base, recursive: true); }
                catch { /* Do not replace the setup failure with a cleanup failure. */ }
                throw;
            }
        }
        public void Dispose() => Directory.Delete(_base, recursive: true);
        private static Microsoft.Win32.SafeHandles.SafeFileHandle OpenDirectoryHandle(string path)
        {
            // SetFileInformationByHandle requires FILE_WRITE_ATTRIBUTES; FILE_READ_ATTRIBUTES alone
            // opens successfully on Windows but produces access denied when enabling the flag.
            var handle = CreateFileW(path, 0x100, 0x7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new System.ComponentModel.Win32Exception(error, "Unable to open case-sensitive fixture directory.");
            }
            return handle;
        }
        private static bool SetCaseSensitive(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
        {
            var info = new FILE_CASE_SENSITIVE_INFO { Flags = 1 };
            return SetFileInformationByHandle(handle, 23, ref info, (uint)System.Runtime.InteropServices.Marshal.SizeOf<FILE_CASE_SENSITIVE_INFO>());
        }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)] private struct FILE_CASE_SENSITIVE_INFO { public uint Flags; }
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)] [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, ref FILE_CASE_SENSITIVE_INFO info, uint size);
    }
}
