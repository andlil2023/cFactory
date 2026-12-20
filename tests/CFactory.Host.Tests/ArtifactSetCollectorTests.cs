using CFactory.Core;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32.SafeHandles;
using System.Security.Principal;

namespace CFactory.Host.Tests;

public sealed class ArtifactSetCollectorTests
{
    [Theory]
    [InlineData("count", 1, 3, 5, 8, 1)]
    [InlineData("per-file", 2, 2, 4, 8, 1)]
    [InlineData("generation", 2, 3, 4, 8, 2)]
    [InlineData("run", 2, 3, 8, 4, 2)]
    public void StagesEqualityButDoesNotCreateAnExtraFileOrWriteAnExcessByte(
        string limit, int maxFiles, int maxFileBytes, int maxGenerationBytes, int remainingRunBytes,
        int filesAtEquality)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        var policy = Policy(maxFiles, maxFileBytes, maxGenerationBytes);
        tree.WriteOutput("a.txt", "ab");
        if (filesAtEquality == 2) tree.WriteOutput("b.txt", "cd");

        using (var exact = ArtifactSetCollector.Collect(tree.Source, tree.Private, tree.Boundaries, policy, remainingRunBytes))
        {
            Assert.Equal(2L * filesAtEquality, exact.TotalBytes);
            Assert.Equal(filesAtEquality, exact.Entries.Count);
            Assert.Equal(Enumerable.Repeat(2L, filesAtEquality), ScratchLengths(exact.Candidate.Path));
        }
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));

        // For aggregate failures, keep the input lengths identical so either enumeration
        // order must leave two staged bytes in the first file and one in the second.
        if (limit == "generation") policy = Policy(maxFiles, maxFileBytes, maxGenerationBytes - 1);
        if (limit == "run") remainingRunBytes--;
        if (limit == "per-file") tree.WriteOutput("a.txt", "abc");
        if (limit == "count") tree.WriteOutput("b.txt", "cd");

        long[]? rejectedLengths = null;
        var rejection = Assert.Throws<InvalidDataException>(() => ArtifactSetCollector.Collect(
            tree.Source, tree.Private, tree.Boundaries, policy, remainingRunBytes,
            path => rejectedLengths = ScratchLengths(path)));
        Assert.Contains(limit == "count" ? "file count" : "byte allowance", rejection.Message);
        Assert.NotNull(rejectedLengths);
        Assert.Equal(limit is "count" or "per-file" ? new long[] { 2 } : new long[] { 2, 1 }, rejectedLengths);
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
    }

    [Theory]
    [InlineData("source-copy")]
    [InlineData("worktree")]
    [InlineData("git")]
    public void RejectsPrivateStorageInsideAnyExcludedTreeBeforeStaging(string exclusion)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "a");
        string destination = Directory.CreateDirectory(Path.Combine(tree.Root, exclusion, "private-sibling")).FullName;
        var error = Assert.Throws<IOException>(() => ArtifactSetCollector.Collect(
            tree.Source, destination, tree.Boundaries, Policy(2, 4, 4), 4));
        Assert.Contains("separate", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RejectsPrivateStorageInCommonGitDirectoryOutsideWorktreeRegistration(bool supplyCommonDirectory)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "a");
        string common = Directory.CreateDirectory(Path.Combine(tree.Root, "repo", ".git")).FullName;
        string registration = Directory.CreateDirectory(Path.Combine(common, "worktrees", "run")).FullName;
        string destination = Directory.CreateDirectory(Path.Combine(common, "private-scratch")).FullName;
        var boundaries = new ArtifactStorageBoundaries(registration, tree.Boundaries.Worktree,
            tree.Boundaries.DisposableSourceCopy, supplyCommonDirectory ? common : null!);

        if (supplyCommonDirectory)
            Assert.Contains("separate", Assert.Throws<IOException>(Collect).Message);
        else
            Assert.Equal(nameof(ArtifactStorageBoundaries.CommonGitDirectory),
                Assert.Throws<ArgumentNullException>(Collect).ParamName);
        Assert.Empty(Directory.GetFileSystemEntries(destination));

        void Collect()
        {
            using var collection = ArtifactSetCollector.Collect(tree.Source, destination, boundaries, Policy(2, 4, 4), 4);
        }
    }

    [Fact]
    public void RejectsOrdinaryDirectoryUnderRedirectedAncestorBeforeStaging()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "a");
        string target = Directory.CreateDirectory(Path.Combine(tree.Boundaries.Worktree, "ordinary-child")).FullName;
        string junction = Path.Combine(tree.Root, "redirect");
        RedirectTestSupport.CreateDirectoryRedirect(junction, tree.Boundaries.Worktree, junction: true);
        try
        {
            var error = Assert.Throws<IOException>(() => ArtifactSetCollector.Collect(tree.Source,
                Path.Combine(junction, "ordinary-child"), tree.Boundaries, Policy(2, 4, 4), 4));
            Assert.Contains("reparse point", error.Message);
            Assert.Empty(Directory.GetFileSystemEntries(target));
        }
        finally { Directory.Delete(junction); }
    }

    [Fact]
    public void CandidateCannotBeRenamedAndDisposalPreservesUnownedReplacementPayload()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "a");
        tree.WriteOutput("b.txt", "b");
        tree.WriteOutput("c.txt", "c");
        var collection = ArtifactSetCollector.Collect(tree.Source, tree.Private, tree.Boundaries, Policy(3, 4, 4), 4);
        string replacement;
        string original;
        using (collection)
        {
            string candidate = Assert.Single(Directory.GetDirectories(tree.Private));
            var moved = Path.Combine(tree.Root, "moved");
            Assert.ThrowsAny<IOException>(() => Directory.Move(candidate, moved));
            Assert.False(Directory.Exists(moved));

            replacement = Path.Combine(candidate, collection.Entries[0].ScratchName);
            original = Path.Combine(candidate, collection.Entries[1].ScratchName);
            File.Move(replacement, Path.Combine(tree.Root, "moved-payload"));
            File.WriteAllText(replacement, "unrelated");
            File.Delete(Path.Combine(candidate, collection.Entries[2].ScratchName));
        }
        Assert.False(File.Exists(original));
        Assert.Equal(replacement, Assert.Single(Directory.GetFileSystemEntries(Path.GetDirectoryName(replacement)!)));
        Assert.Equal("unrelated", File.ReadAllText(replacement));
    }

    [Fact]
    public void RemovesMovedPayloadWithoutOpeningInaccessibleReplacement()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "a");
        tree.WriteOutput("b.txt", "b");
        using var collection = ArtifactSetCollector.Collect(tree.Source, tree.Private, tree.Boundaries, Policy(2, 4, 4), 4);
        var directory = Assert.Single(Directory.GetDirectories(tree.Private));
        var replacement = new FileInfo(Path.Combine(directory, collection.Entries[0].ScratchName));
        RenameWithinPinnedDirectory(replacement.FullName);
        Assert.False(File.Exists(replacement.FullName));
        Assert.True(File.Exists(Path.Combine(directory, "moved")));
        File.WriteAllText(replacement.FullName, "not ours");
        using var user = WindowsIdentity.GetCurrent();
        // Acquire restoration rights before restricting the file. Do not depend on
        // reopening it by path under the runner's newly restricted permissions.
        using var control = replacement.Create(FileMode.Open, FileSystemRights.Read | FileSystemRights.ChangePermissions,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None, null);
        var original = control.GetAccessControl();
        var restricted = control.GetAccessControl();
        restricted.AddAccessRule(new FileSystemAccessRule(user.User!,
            FileSystemRights.ReadAttributes | FileSystemRights.ReadData | FileSystemRights.Delete, AccessControlType.Deny));
        try
        {
            control.SetAccessControl(restricted);
            Assert.Throws<UnauthorizedAccessException>(() => File.ReadAllBytes(replacement.FullName));
            collection.Dispose();
            Assert.Equal(replacement.FullName, Assert.Single(Directory.GetFileSystemEntries(directory)));
        }
        finally
        {
            original.SetSecurityDescriptorBinaryForm(original.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            control.SetAccessControl(original);
        }
        Assert.Equal("not ours", File.ReadAllText(replacement.FullName));
    }

    // A full destination path can cause Windows to reopen the pinned parent with
    // incompatible sharing. A simple NT rename acts in the file's existing parent.
    private static void RenameWithinPinnedDirectory(string path)
    {
        using var file = CreateFileW(path, 0x10000 /* DELETE */, 7 /* share all */, IntPtr.Zero,
            3 /* OPEN_EXISTING */, 0x00200000 /* OPEN_REPARSE_POINT */, IntPtr.Zero);
        if (file.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        byte[] name = System.Text.Encoding.Unicode.GetBytes("moved");
        // FILE_RENAME_INFORMATION: no replacement, null RootDirectory, byte count, name.
        int offset = 2 * IntPtr.Size;
        byte[] info = new byte[offset + sizeof(int) + name.Length];
        BitConverter.TryWriteBytes(info.AsSpan(offset), name.Length);
        name.CopyTo(info, offset + sizeof(int));
        int status = NtSetInformationFile(file, out _, info, (uint)info.Length, 10 /* FileRenameInformation */);
        Assert.True(status == 0, $"Same-directory rename failed: NTSTATUS 0x{status:X8}");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { internal IntPtr Status; internal UIntPtr Information; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle file, out IoStatusBlock status,
        byte[] information, uint length, int informationClass);

    [Fact]
    public void InitializationFailureSurvivesFailedRollbackAndCleanupRetry()
    {
        using var tree = new TempTree();
        using var storage = PrivateArtifactCandidate.OpenStorage(tree.Private, tree.Source, tree.Boundaries);
        var candidate = new PrivateArtifactCandidate(storage);
        var failure = new IOException("Initialization failed");
        var path = Path.Combine(candidate.Path, "00000000");
        try
        {
            var actual = Assert.Throws<IOException>(() => candidate.CreatePayload(out _, () =>
            {
                File.SetAttributes(path, FileAttributes.ReadOnly);
                throw failure;
            }));
            Assert.Same(failure, actual);
            candidate.CleanupAfterFailure(actual);
            var pending = Assert.IsType<PrivateArtifactCandidate.CleanupPendingException>(
                actual.Data[typeof(PrivateArtifactCandidate.CleanupPendingException)]);
            Assert.True(File.Exists(path));
            File.SetAttributes(path, FileAttributes.Normal);
            pending.Retry();
            Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
        }
        finally
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            candidate.Dispose();
        }
    }

    [Fact]
    public void RejectedPayloadBlockedByReaderReportsPendingCleanupWithoutMaskingRejection()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var tree = new TempTree();
        tree.WriteOutput("a.txt", "payload");
        FileStream? reader = null;
        string? payload = null;
        PrivateArtifactCandidate.CleanupPendingException? pending = null;
        try
        {
            var rejection = Assert.Throws<InvalidDataException>(() => ArtifactSetCollector.Collect(
                tree.Source, tree.Private, tree.Boundaries, Policy(2, 4, 8), 8, path =>
                {
                    payload = Assert.Single(Directory.GetFiles(path));
                    reader = new FileStream(payload, FileMode.Open, FileAccess.Read, FileShare.Read);
                }));
            pending = Assert.IsType<PrivateArtifactCandidate.CleanupPendingException>(
                rejection.Data[typeof(PrivateArtifactCandidate.CleanupPendingException)]);
            Assert.Contains("byte allowance", rejection.Message);
            Assert.Equal(Path.GetFileName(payload), pending.ScratchName);
            Assert.True(File.Exists(payload));
        }
        finally
        {
            reader?.Dispose();
            pending?.Retry();
        }
        Assert.Empty(Directory.GetFileSystemEntries(tree.Private));
    }

    private static long[] ScratchLengths(string path) => Directory.GetFiles(path)
        .OrderBy(f => f, StringComparer.Ordinal).Select(f => new FileInfo(f).Length).ToArray();

    private static ArtifactPolicySnapshot Policy(int files, long perFile, long generation) => ArtifactPolicySnapshot.Capture(new ArtifactGenerationConfig
    {
        Enabled = true, MaxFiles = files, MaxFileBytes = perFile, MaxGenerationBytes = generation,
        Projects = new Dictionary<string, ArtifactProject> { ["p"] = new() { Project = "p.csproj" } },
        AllowedExtensions = [".txt"], AllowedDestinations = ["*.txt"], ProtectedPaths = ["never"]
    });

    private sealed class TempTree : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "collector-" + Guid.NewGuid().ToString("N"));
        public string Source { get; }
        public string Private { get; }
        public ArtifactStorageBoundaries Boundaries { get; }

        public TempTree()
        {
            string copy = Make("source-copy");
            Source = Directory.CreateDirectory(Path.Combine(copy, "output")).FullName;
            Private = Make("private");
            string git = Make("git");
            Boundaries = new(git, Make("worktree"), copy, git);
        }

        private string Make(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;
        public void WriteOutput(string name, string text) => File.WriteAllText(Path.Combine(Source, name), text);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
