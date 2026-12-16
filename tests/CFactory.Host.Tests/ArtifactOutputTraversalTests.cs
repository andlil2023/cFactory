using CFactory.Core;
using System.Security.AccessControl;
using System.Security.Principal;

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
    }

    [Fact]
    public void ProtectedWrongSuffixIsNotDelivered()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(Path.Combine(tree.Root, "nested"));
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
            var delivered = new List<string>();
            var rejection = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root,
                Policy("allowed/*.txt"), (name, _) => delivered.Add(name)));
            Assert.Contains("not permitted", rejection.Message);
            Assert.Empty(delivered);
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

    [SymbolicLinkTheory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("directory")]
    [InlineData("leaf")]
    [InlineData("replacement")]
    public void SymbolicLinkStopsTraversal(string kind) => RedirectStopsTraversalBeforeOutsideEnumerationOrDelivery(kind, false);

    [Theory]
    [InlineData("root")]
    [InlineData("ancestor")]
    [InlineData("directory")]
    [InlineData("replacement")]
    public void JunctionStopsTraversal(string kind) => RedirectStopsTraversalBeforeOutsideEnumerationOrDelivery(kind, true);

    private static void RedirectStopsTraversalBeforeOutsideEnumerationOrDelivery(string kind, bool junction)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var outside = Directory.CreateDirectory(Path.Combine(tree.Root, "..", "outside")).FullName;
        var sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "outside");
        var assigned = tree.Root;
        var child = Path.Combine(tree.Root, "child");
        var nested = kind is "directory" or "replacement";
        var policy = Policy(nested ? "child/*.txt" : "*.txt");
        Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateOutput(nested ? "child/sentinel.txt" : "sentinel.txt"));
        switch (kind)
        {
            case "root":
                Directory.Delete(assigned);
                RedirectTestSupport.CreateDirectoryRedirect(assigned, outside, junction);
                break;
            case "ancestor":
                Directory.CreateDirectory(Path.Combine(outside, "ordinary"));
                File.Move(sentinel, Path.Combine(outside, "ordinary", "sentinel.txt"));
                RedirectTestSupport.CreateDirectoryRedirect(child, outside, junction);
                assigned = Path.Combine(child, "ordinary");
                break;
            case "directory": RedirectTestSupport.CreateDirectoryRedirect(child, outside, junction); break;
            case "leaf": File.CreateSymbolicLink(Path.Combine(assigned, "sentinel.txt"), sentinel); break;
            case "replacement": Directory.CreateDirectory(child); break;
        }
        var enumerated = new List<string>();
        var delivered = new List<string>();
        var replaced = false;
        var error = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(assigned, policy,
            (name, _) => delivered.Add(name), prefix =>
            {
                enumerated.Add(prefix);
                if (kind != "replacement" || prefix.Length != 0) return;
                Directory.Delete(child);
                RedirectTestSupport.CreateDirectoryRedirect(child, outside, junction);
                Assert.Equal("outside", File.ReadAllText(Path.Combine(child, "sentinel.txt")));
                replaced = true;
            }));
        Assert.Contains("reparse point", error.Message);
        Assert.Equal(kind == "replacement", replaced);
        if (kind is "root" or "ancestor") Assert.Empty(enumerated);
        else Assert.Equal("", Assert.Single(enumerated));
        Assert.Empty(delivered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsReplacementEvenWhenOldNameStillOpens(bool shortAlias)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        const string approved = "DENIED~1.TXT";
        var path = Path.Combine(tree.Root, approved);
        var policy = Policy(approved);
        Assert.Equal(ArtifactPathDecision.Match, policy.EvaluateOutput(approved));
        Assert.NotEqual(ArtifactPathDecision.Match, policy.EvaluateOutput("DeniedFileName.txt"));
        File.WriteAllText(path, "original");
        var delivered = new List<string>();
        var replaced = false;
        var error = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, policy,
            (name, _) => delivered.Add(name), _ =>
            {
                File.Move(path, Path.Combine(tree.Root, "..", "original.txt"));
                File.WriteAllText(shortAlias ? Path.Combine(tree.Root, "DeniedFileName.txt") : path, "replacement");
                Assert.Equal("replacement", File.ReadAllText(path));
                replaced = true;
            }));
        Assert.True(replaced);
        Assert.Contains("identity changed", error.Message);
        Assert.Empty(delivered);
    }

    [Fact]
    public void SameIdentityWithDifferentSpellingIsNotDeliveredUnderStaleName()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var original = Path.Combine(tree.Root, "item.txt");
        var intermediate = Path.Combine(tree.Root, "temp.txt");
        File.WriteAllText(original, "same file");
        var delivered = new List<string>();
        var error = Assert.Throws<IOException>(() => ArtifactOutputTraversal.Traverse(tree.Root, Policy("*.txt"),
            (name, _) => delivered.Add(name), _ =>
            {
                File.Move(original, intermediate);
                File.Move(intermediate, Path.Combine(tree.Root, "ITEM.txt"));
                Assert.Equal("same file", File.ReadAllText(original));
            }));
        Assert.Contains("spelling changed", error.Message);
        Assert.Empty(delivered);
    }

    [Fact]
    public void TraversesReadableAssignmentWithoutListingItsAncestor()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var parent = new DirectoryInfo(tree.Root);
        var assigned = parent.CreateSubdirectory("assigned");
        File.WriteAllText(Path.Combine(assigned.FullName, "inside.txt"), "inside");
        using var user = WindowsIdentity.GetCurrent();
        var original = parent.GetAccessControl(AccessControlSections.Access);
        var restricted = parent.GetAccessControl(AccessControlSections.Access);
        restricted.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.ListDirectory,
            InheritanceFlags.None, PropagationFlags.None, AccessControlType.Deny));
        try
        {
            parent.SetAccessControl(restricted);
            Assert.Throws<UnauthorizedAccessException>(() => parent.GetFileSystemInfos());
            var delivered = new List<string>();
            Assert.True(ArtifactOutputTraversal.Traverse(assigned.FullName, Policy("*.txt"),
                (name, _) => delivered.Add(name)));
            Assert.Equal("inside.txt", Assert.Single(delivered));
        }
        finally
        {
            // Mark the original DACL for persistence even though it was read, not edited.
            original.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            parent.SetAccessControl(original);
        }
    }

    [Fact]
    public void CallbackFailureReleasesBorrowedStreamAndEntireDirectoryChain()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var assigned = Directory.CreateDirectory(Path.Combine(tree.Root, "assigned")).FullName;
        var nested = Directory.CreateDirectory(Path.Combine(assigned, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, "inside.txt"), "inside");
        Stream? borrowed = null;
        var expected = new InvalidOperationException("consumer failed");
        Assert.Same(expected, Assert.Throws<InvalidOperationException>(() => ArtifactOutputTraversal.Traverse(
            assigned, Policy("nested/*.txt"), (_, stream) => { borrowed = stream; throw expected; })));
        Assert.NotNull(borrowed);
        Assert.False(borrowed.CanRead);
        Directory.Move(tree.Root, tree.Root + "-moved");
    }

    [Fact]
    public void ExtendedDriveRootPreservesLiteralTrailingDot()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var ordinary = Path.Combine(tree.Root, "output");
        var literal = @"\\?\" + ordinary + ".";
        Directory.CreateDirectory(ordinary);
        File.WriteAllText(Path.Combine(ordinary, "item.txt"), "neighbour");
        Directory.CreateDirectory(literal);
        try
        {
            File.WriteAllText(Path.Combine(literal, "item.txt"), "literal");
            Assert.Equal("neighbour", File.ReadAllText(Path.Combine(ordinary, "item.txt")));
            var delivered = new List<string>();
            Assert.True(ArtifactOutputTraversal.Traverse(literal, Policy("*.txt"), (_, stream) =>
            {
                using var reader = new StreamReader(stream, leaveOpen: true);
                delivered.Add(reader.ReadToEnd());
            }));
            Assert.Equal("literal", Assert.Single(delivered));
        }
        finally { Directory.Delete(literal, true); }
    }

    [Fact]
    public void UnsupportedExtendedNamespaceCannotFallBackToReadableLocalTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Keep the fixture on the working drive even when TEMP is on another volume.
        var local = Directory.CreateDirectory(Path.Combine(Environment.CurrentDirectory, "artifact-local-" + Guid.NewGuid().ToString("N")));
        try
        {
            File.WriteAllText(Path.Combine(local.FullName, "item.txt"), "readable");
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, local.FullName);
            Assert.False(Path.IsPathRooted(relative));
            Assert.Equal("readable", File.ReadAllText(Path.Combine(relative, "item.txt")));
            var error = Assert.Throws<IOException>(() => VerifiedArtifactDirectory.OpenRoot(@"\\?\" + relative));
            Assert.Contains("local DOS drive", error.Message);
        }
        finally { local.Delete(true); }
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
        public void Dispose() => RedirectTestSupport.DeleteTree(_base);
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
