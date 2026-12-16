using System.Runtime.InteropServices;

namespace CFactory.Host.Tests;

public sealed class VerifiedArtifactDirectoryTests
{
    [Fact]
    public void SuccessfulEmptyBatchFailsClosedInsteadOfReportingEnumerationComplete()
    {
        Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ValidateReturnedByteCount(0));
        VerifiedArtifactDirectory.ValidateReturnedByteCount(12);
    }

    [Fact]
    public void EnumerationLoopRejectsSuccessfulEmptyBatchButAcceptsNoMoreFiles()
    {
        static void WriteRecord(IntPtr buffer)
        {
            for (var i = 0; i < 32; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, 0);
            Marshal.WriteInt32(buffer, 8, 4);
            Marshal.WriteInt16(buffer, 12, 'o');
            Marshal.WriteInt16(buffer, 14, 'k');
        }

        var calls = 0;
        var successfulEmpty = VerifiedArtifactDirectory.EnumerateNames((buffer, _) =>
        {
            calls++;
            if (calls == 1) { WriteRecord(buffer); return (0, 20UL); }
            return (0, 0UL);
        });
        using (var iterator = successfulEmpty.GetEnumerator())
        {
            Assert.True(iterator.MoveNext());
            Assert.Equal("ok", iterator.Current);
            Assert.Throws<IOException>(() => iterator.MoveNext());
        }

        calls = 0;
        var exhausted = VerifiedArtifactDirectory.EnumerateNames((buffer, _) =>
        {
            calls++;
            if (calls == 1) { WriteRecord(buffer); return (0, 20UL); }
            return (unchecked((int)0x80000006), 0UL);
        });
        Assert.Equal(new[] { "ok" }, exhausted);
    }

    [Fact]
    public void DirectoryBatchParserUsesOnlyCompleteReturnedRecords()
    {
        var buffer = Marshal.AllocHGlobal(32);
        try
        {
            for (var i = 0; i < 32; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, 0, 0);
            Marshal.WriteInt32(buffer, 8, 4);
            Marshal.WriteInt16(buffer, 12, 'o');
            Marshal.WriteInt16(buffer, 14, 'k');
            Assert.Equal(new[] { "ok" }, VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 16));
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 0).ToArray());
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 11).ToArray());
            Marshal.WriteInt32(buffer, 8, 10);
            Assert.Throws<IOException>(() => VerifiedArtifactDirectory.ParseDirectoryBatch(buffer, 16).ToArray());
        }
        finally { Marshal.FreeHGlobal(buffer); }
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
        Assert.Contains("inside.txt", nested.EnumerateNames());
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
        Assert.Contains("sentinel.txt", child.EnumerateNames());
        Assert.False(File.Exists(Path.Combine(movedPath, "sentinel.txt")));
    }

    [Fact]
    public void RedirectedRootIsRejected()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(tree.Outside);
        Directory.Delete(tree.Root);
        Directory.CreateSymbolicLink(tree.Root, tree.Outside);
        Assert.ThrowsAny<Exception>(() => VerifiedArtifactDirectory.OpenRoot(tree.Root));
    }

    [Fact]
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
    public void ReplacementByRedirectAfterEnumerationIsRejectedWithoutDescent()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        Directory.CreateDirectory(Path.Combine(tree.Root, "swap"));
        Directory.CreateDirectory(tree.Outside);
        File.WriteAllText(Path.Combine(tree.Outside, "sentinel.txt"), "sentinel");

        using var root = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        Assert.Contains("swap", root.EnumerateNames());
        Directory.Delete(Path.Combine(tree.Root, "swap"));
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "swap"), tree.Outside);
        Assert.ThrowsAny<Exception>(() => root.OpenChildDirectory("swap"));
    }

    private sealed class TempTree : IDisposable
    {
        private readonly string _base = Path.Combine(Path.GetTempPath(), "verified-artifact-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(_base, "root");
        public string Outside => Path.Combine(_base, "outside");
        public TempTree() { Directory.CreateDirectory(Root); }
        public void Dispose() => Directory.Delete(_base, recursive: true);
    }
}
