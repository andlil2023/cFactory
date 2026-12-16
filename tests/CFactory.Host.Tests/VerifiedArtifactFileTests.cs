using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using CFactory.Host;

namespace CFactory.Host.Tests;

public sealed class VerifiedArtifactFileTests
{
    [Fact]
    public void VerifiedRegularFileCanBeCopiedFromSameHandle()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var bytes = System.Text.Encoding.UTF8.GetBytes("verified bytes");
        File.WriteAllBytes(Path.Combine(tree.Root, "artifact.txt"), bytes);
        using var directory = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        SafeFileHandle? identityHandle = null;
        using var file = VerifiedArtifactFile.Open(directory, "artifact.txt", handle => identityHandle = handle);
        using var destination = new MemoryStream();
        file.WithReadStream(source =>
        {
            Assert.IsType<FileStream>(source);
            Assert.Same(identityHandle, ((FileStream)source).SafeFileHandle);
            var result = BoundedUtf8Copy.Copy(source, destination, 1024);
            Assert.Equal(bytes.Length, result.Length);
            Assert.Equal(SHA256.HashData(bytes), result.Sha256);
        });
        Assert.Equal(bytes, destination.ToArray());
        Assert.Equal(SHA256.HashData(bytes), SHA256.HashData(destination.ToArray()));
    }

    [Fact]
    public void HardLinkWithOutsideNameIsRejectedBeforeConsumerReceivesStream()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var outside = Path.Combine(tree.Base, "outside.txt");
        File.WriteAllText(outside, "linked");
        Assert.True(CreateHardLink(Path.Combine(tree.Root, "inside.txt"), outside, IntPtr.Zero));
        using var directory = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        var called = false;
        var error = Assert.Throws<IOException>(() =>
        {
            using var file = VerifiedArtifactFile.Open(directory, "inside.txt");
            file.WithReadStream(_ => called = true);
        });
        Assert.Contains("singly-linked", error.Message);
        Assert.False(called);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AdditionalLinkInvalidatesLoanAtEitherBoundary(bool beforeLoan)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var inside = Path.Combine(tree.Root, "artifact.txt");
        File.WriteAllText(inside, "original");
        using var directory = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        using var file = VerifiedArtifactFile.Open(directory, "artifact.txt");
        void AddLink() => Assert.True(CreateHardLink(Path.Combine(tree.Base, "outside.txt"), inside, IntPtr.Zero));
        if (beforeLoan) AddLink();
        var called = false;
        var error = Assert.Throws<IOException>(() => file.WithReadStream(_ =>
        {
            called = true;
            if (!beforeLoan) AddLink();
        }));
        Assert.Contains("singly-linked", error.Message);
        Assert.Equal(!beforeLoan, called);
    }

    [Fact]
    public void MissingIdentityProofRejectsOpenedLeafBeforeConsumer()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        File.WriteAllText(Path.Combine(tree.Root, "artifact.txt"), "real file");
        using var directory = VerifiedArtifactDirectory.OpenRoot(tree.Root);
        var identityQueried = false;
        var consumerCalled = false;
        var error = Assert.ThrowsAny<Exception>(() =>
        {
            using var file = VerifiedArtifactFile.Open(directory, "artifact.txt", (SafeFileHandle handle, out uint attributes, out uint links) =>
            {
                identityQueried = true;
                Assert.False(handle.IsClosed);
                attributes = 0;
                links = 0;
                System.Runtime.InteropServices.Marshal.SetLastPInvokeError(5);
                return false;
            });
            file.WithReadStream(_ => consumerCalled = true);
        });
        Assert.IsType<System.ComponentModel.Win32Exception>(error);
        Assert.True(identityQueried);
        Assert.False(consumerCalled);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr securityAttributes);

    private sealed class TempTree : IDisposable
    {
        public string Base { get; } = Path.Combine(Path.GetTempPath(), "verified-file-" + Guid.NewGuid().ToString("N"));
        public string Root => Path.Combine(Base, "root");
        public TempTree() => Directory.CreateDirectory(Root);
        public void Dispose() => Directory.Delete(Base, recursive: true);
    }
}
