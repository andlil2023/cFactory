using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CFactory.Host;

/// <summary>A regular singly-linked file, lent only while its verified handle remains open.</summary>
internal sealed class VerifiedArtifactFile : IDisposable
{
    private readonly SafeFileHandle _handle;

    private VerifiedArtifactFile(SafeFileHandle handle) => _handle = handle;

    internal static VerifiedArtifactFile Open(VerifiedArtifactDirectory parent, string component) =>
        Open(parent, component, QueryNativeIdentity);

    // Observe the exact handle passed to the production native identity query, without
    // replacing or bypassing that query.
    internal static VerifiedArtifactFile Open(VerifiedArtifactDirectory parent, string component,
        Action<SafeFileHandle> identityQueryObserver) =>
        Open(parent, component, (SafeFileHandle handle, out uint attributes, out uint linkCount) =>
            QueryNativeIdentity(handle, out attributes, out linkCount, identityQueryObserver));

    private static bool QueryNativeIdentity(SafeFileHandle handle, out uint attributes, out uint linkCount) =>
        QueryNativeIdentity(handle, out attributes, out linkCount, null);

    private static bool QueryNativeIdentity(SafeFileHandle handle, out uint attributes, out uint linkCount,
        Action<SafeFileHandle>? nativeCallObserver)
    {
        attributes = 0;
        linkCount = 0;
        // Observe the exact value evaluated as the native call's handle argument. Keeping
        // the observation in the argument expression ensures a future query-handle change
        // cannot leave the test observing the stream handle instead.
        if (!Native.GetFileInformationByHandle(ObserveNativeQueryHandle(handle, nativeCallObserver), out var info)) return false;
        attributes = info.FileAttributes;
        linkCount = info.NumberOfLinks;
        return true;
    }

    private static SafeFileHandle ObserveNativeQueryHandle(SafeFileHandle handle, Action<SafeFileHandle>? observer)
    {
        observer?.Invoke(handle);
        return handle;
    }

    // Query itself is injectable so tests can model a failed native identity query on an
    // already-opened real handle, rather than merely vetoing the query in advance.
    internal delegate bool IdentityQuery(SafeFileHandle handle, out uint attributes, out uint linkCount);

    internal static VerifiedArtifactFile Open(VerifiedArtifactDirectory parent, string component,
        IdentityQuery identityQuery)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(identityQuery);
        var handle = parent.OpenChild(component, directory: false);
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (Native.GetFileType(handle) != Native.FILE_TYPE_DISK)
                throw new IOException("Artifact is not a disk file.");
            if (!identityQuery(handle, out var attributes, out var linkCount))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((attributes & (Native.FILE_ATTRIBUTE_DIRECTORY | Native.FILE_ATTRIBUTE_REPARSE_POINT)) != 0 || linkCount != 1)
                throw new IOException("Artifact identity is not a regular singly-linked file.");
            return new VerifiedArtifactFile(handle);
        }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Provides a stream over the identity-checked handle for the duration of the callback.</summary>
    internal void WithReadStream(Action<Stream> consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        using var stream = new FileStream(_handle, FileAccess.Read, 4096, isAsync: false);
        consumer(stream);
    }

    internal bool UsesVerifiedHandle(Stream stream) =>
        stream is FileStream fileStream && ReferenceEquals(fileStream.SafeFileHandle, _handle);

    public void Dispose() => _handle.Dispose();

    private static class Native
    {
        internal const uint FILE_TYPE_DISK = 1;
        internal const uint FILE_ATTRIBUTE_DIRECTORY = 0x10, FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetFileType(SafeFileHandle handle);
        [StructLayout(LayoutKind.Sequential)] internal struct FileInfo { public uint FileAttributes; public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime; public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow; }
        [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
    }
}
