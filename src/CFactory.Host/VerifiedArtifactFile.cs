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
        if (!VerifiedArtifactDirectory.Native.GetFileInformationByHandle(ObserveNativeQueryHandle(handle, nativeCallObserver), out var info)) return false;
        attributes = (uint)info.Attributes;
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
        IdentityQuery identityQuery, Guid? expectedId = null)
    {
        ArgumentNullException.ThrowIfNull(parent);
        ArgumentNullException.ThrowIfNull(identityQuery);
        var handle = parent.OpenChild(component, directory: false, expectedId);
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (Native.GetFileType(handle) != Native.FILE_TYPE_DISK)
                throw new IOException("Artifact is not a disk file.");
            CheckIdentity(handle, identityQuery);
            return new VerifiedArtifactFile(handle);
        }
        catch { handle.Dispose(); throw; }
    }

    private static void CheckIdentity(SafeFileHandle handle, IdentityQuery query)
    {
        if (!query(handle, out var attributes, out var linkCount))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (((FileAttributes)attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 || linkCount != 1)
            throw new IOException("Artifact identity is not a regular singly-linked file.");
    }

    /// <summary>Provides a stream over the identity-checked handle for the duration of the callback.</summary>
    internal void WithReadStream(Action<Stream> consumer)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        using var stream = new FileStream(_handle, FileAccess.Read, 4096, isAsync: false);
        // A second name can appear without changing the open handle. Check at both
        // boundaries of the provisional loan; these are not continuous filesystem monitoring.
        CheckIdentity(_handle, QueryNativeIdentity);
        consumer(stream);
        CheckIdentity(_handle, QueryNativeIdentity);
    }

    internal static VerifiedArtifactFile Open(VerifiedArtifactDirectory parent, VerifiedArtifactDirectory.Entry entry) =>
        Open(parent, entry.Name, QueryNativeIdentity, entry.FileId);

    public void Dispose() => _handle.Dispose();

    private static class Native
    {
        internal const uint FILE_TYPE_DISK = 1;
        [DllImport("kernel32.dll", SetLastError = true)] internal static extern uint GetFileType(SafeFileHandle handle);
    }
}
