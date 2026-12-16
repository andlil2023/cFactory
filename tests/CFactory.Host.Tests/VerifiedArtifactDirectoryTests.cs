using System.Runtime.InteropServices;

namespace CFactory.Host.Tests;

public sealed class VerifiedArtifactDirectoryTests
{
    private static void WriteRecord(IntPtr buffer)
    {
        Marshal.WriteInt32(buffer, 0, 0);
        Marshal.WriteInt32(buffer, 60, 4);
        Marshal.StructureToPtr(Guid.NewGuid(), buffer + 72, false);
        Marshal.WriteInt16(buffer, 88, 'o');
        Marshal.WriteInt16(buffer, 90, 'k');
    }

    [Fact]
    public void EnumerationLoopRejectsSuccessfulEmptyBatchButAcceptsNoMoreFiles()
    {
        var calls = 0;
        var successfulEmpty = VerifiedArtifactDirectory.EnumerateEntries((buffer, _) =>
        {
            calls++;
            if (calls == 1) { WriteRecord(buffer); return (0, 92UL); }
            return (0, 0UL);
        });
        using (var iterator = successfulEmpty.GetEnumerator())
        {
            Assert.True(iterator.MoveNext());
            Assert.Equal("ok", iterator.Current.Name);
            Assert.Throws<IOException>(() => iterator.MoveNext());
        }

        calls = 0;
        var exhausted = VerifiedArtifactDirectory.EnumerateEntries((buffer, _) =>
        {
            calls++;
            if (calls == 1) { WriteRecord(buffer); return (0, 92UL); }
            return (unchecked((int)0x80000006), 0UL);
        });
        Assert.Equal("ok", Assert.Single(exhausted).Name);
    }

    [Fact]
    public void DirectoryBatchParserUsesOnlyCompleteReturnedRecords()
    {
        var buffer = Marshal.AllocHGlobal(128);
        try
        {
            WriteRecord(buffer);
            Assert.Equal("ok", Assert.Single(VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 92)).Name);
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 0).ToArray());
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 11).ToArray());
            Marshal.WriteInt32(buffer, 60, 10);
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 92).ToArray());
            WriteRecord(buffer);
            Marshal.WriteInt32(buffer, 0, 96);
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 100).ToArray());
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Fact]
    public void CapturedVolumeSurvivesDriveRemapWithoutLookingUpLetterAgain()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        File.WriteAllText(Path.Combine(tree.Root, "original.txt"), "original");
        var device = VerifiedArtifactDirectory.ResolveDrive(tree.Root[..2]);
        // Use an unassigned letter: even a second lookup via a different Win32 API cannot
        // accidentally select the real test volume. Do not change any machine mappings.
        var unused = "ZYXWVUTSRQPONMLKJIHGFEDCBA".Select(c => c + ":")
            .First(d => !Environment.GetLogicalDrives().Contains(d + @"\", StringComparer.OrdinalIgnoreCase));
        var calls = 0;
        using var root = VerifiedArtifactDirectory.OpenRoot(unused + tree.Root[2..], drive =>
        {
            Assert.Equal(unused, drive);
            return ++calls == 1 ? device : @"\Device\HarddiskVolume999999";
        });
        Assert.Equal("original.txt", Assert.Single(root.EnumerateEntries()).Name);
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ChildDirectoryHandleRemainsAuthorityForNestedTraversal()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(Path.Combine(tree.Root, "nested"));
        File.WriteAllText(Path.Combine(tree.Root, "nested", "inside.txt"), "inside");

        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        using var nested = root.OpenChildDirectory("nested");
        Assert.Contains("inside.txt", nested.EnumerateEntries().Select(e => e.Name));
        using var leaf = nested.OpenChild("inside.txt", directory: false);
        Assert.False(leaf.IsInvalid);
    }

    [Fact]
    public void RetainedChildHandlePreventsMoveOutsideRootBeforeEnumeration()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var childPath = Path.Combine(tree.Root, "nested");
        Directory.CreateDirectory(childPath);
        Directory.CreateDirectory(tree.Outside);

        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        using var child = root.OpenChildDirectory("nested");
        var movedPath = Path.Combine(tree.Outside, "moved");
        Assert.ThrowsAny<Exception>(() => Directory.Move(childPath, movedPath));
        File.WriteAllText(Path.Combine(childPath, "sentinel.txt"), "inside");
        Assert.Contains("sentinel.txt", child.EnumerateEntries().Select(e => e.Name));
        Assert.False(File.Exists(Path.Combine(movedPath, "sentinel.txt")));
    }

    [SymbolicLinkFact]
    public void SymbolicLinkRootIsRejected() => RedirectedRootIsRejected(false);

    [Fact]
    public void JunctionRootIsRejected() => RedirectedRootIsRejected(true);

    private static void RedirectedRootIsRejected(bool junction)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(tree.Outside);
        Directory.Delete(tree.Root);
        RedirectTestSupport.CreateDirectoryRedirect(tree.Root, tree.Outside, junction);
        Assert.ThrowsAny<Exception>(() => VerifiedArtifactDirectory.OpenRoot(tree.Root));
    }

    [SymbolicLinkFact]
    public void SymbolicLinkAncestorIsRejected() => RedirectedAncestorOfOrdinaryAssignedRootIsRejected(false);

    [Fact]
    public void JunctionAncestorIsRejected() => RedirectedAncestorOfOrdinaryAssignedRootIsRejected(true);

    private static void RedirectedAncestorOfOrdinaryAssignedRootIsRejected(bool junction)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(tree.Outside);
        Directory.CreateDirectory(Path.Combine(tree.Outside, "ordinary"));
        File.WriteAllText(Path.Combine(tree.Outside, "ordinary", "sentinel.txt"), "outside");
        var ancestor = Path.Combine(tree.Root, "assigned-parent");
        var assignedRoot = Path.Combine(ancestor, "ordinary");
        Directory.CreateDirectory(assignedRoot);
        File.WriteAllText(Path.Combine(assignedRoot, "sentinel.txt"), "inside");
        using (var ordinaryRoot = VerifiedArtifactDirectory.OpenRoot(assignedRoot))
            Assert.Contains("sentinel.txt", ordinaryRoot.EnumerateEntries().Select(e => e.Name));
        using (var extendedRoot = VerifiedArtifactDirectory.OpenRoot("\\\\?\\" + assignedRoot))
            Assert.Contains("sentinel.txt", extendedRoot.EnumerateEntries().Select(e => e.Name));

        // Repoint the exact previously-openable assignment through an ancestor to a
        // target containing an otherwise ordinary directory and an eligible sentinel.
        var ordinaryMoved = Path.Combine(tree.Root, "assigned-parent-moved");
        Directory.Move(ancestor, ordinaryMoved);
        RedirectTestSupport.CreateDirectoryRedirect(ancestor, tree.Outside, junction);
        var rejection = Assert.Throws<IOException>(() => VerifiedArtifactDirectory.OpenRoot(assignedRoot));
        Assert.Contains("reparse point", rejection.Message, StringComparison.OrdinalIgnoreCase);
    }

    [SymbolicLinkFact]
    public void RedirectedInteriorDirectoryAndLeafAreRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(tree.Root);
        Directory.CreateDirectory(tree.Outside);
        File.WriteAllText(Path.Combine(tree.Outside, "sentinel.txt"), "sentinel");
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "redirected"), tree.Outside);
        File.CreateSymbolicLink(Path.Combine(tree.Root, "redirected-leaf"), Path.Combine(tree.Outside, "sentinel.txt"));

        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        Assert.ThrowsAny<Exception>(() => root.OpenChildDirectory("redirected"));
        Assert.ThrowsAny<Exception>(() => root.OpenChild("redirected-leaf", directory: false));
    }

    [Fact]
    public void JunctionInteriorDirectoryIsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(tree.Outside);
        RedirectTestSupport.CreateDirectoryRedirect(Path.Combine(tree.Root, "redirected"), tree.Outside, true);
        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        Assert.ThrowsAny<Exception>(() => root.OpenChildDirectory("redirected"));
    }

    [SymbolicLinkFact]
    public void SymbolicLinkReplacementIsRejected() => ReplacementByRedirectAfterEnumerationIsRejectedWithoutDescent(false);

    [Fact]
    public void JunctionReplacementIsRejected() => ReplacementByRedirectAfterEnumerationIsRejectedWithoutDescent(true);

    private static void ReplacementByRedirectAfterEnumerationIsRejectedWithoutDescent(bool junction)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(Path.Combine(tree.Root, "swap"));
        Directory.CreateDirectory(tree.Outside);
        File.WriteAllText(Path.Combine(tree.Outside, "sentinel.txt"), "sentinel");

        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        Assert.Contains("swap", root.EnumerateEntries().Select(e => e.Name));
        Directory.Delete(Path.Combine(tree.Root, "swap"));
        RedirectTestSupport.CreateDirectoryRedirect(Path.Combine(tree.Root, "swap"), tree.Outside, junction);
        Assert.ThrowsAny<Exception>(() => root.OpenChildDirectory("swap"));
    }

    private sealed class TempTree : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "verified-artifact-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(_base, "root");
        public string Outside => Path.Combine(_base, "outside");
        public TempTree() { Directory.CreateDirectory(Root); }
        public void Dispose() => RedirectTestSupport.DeleteTree(_base);
    }
}
