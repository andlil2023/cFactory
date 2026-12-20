using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CFactory.Host;

internal sealed partial class VerifiedArtifactDirectory
{
    private const uint DeleteAccess = 0x10000, WriteData = 2, FileCreate = 2;

    // A normalized volume GUID path is independent of drive letters and short-name aliases.
    internal string GetPhysicalPath()
    {
        var path = new StringBuilder(512);
        uint length = Native.GetFinalPathNameByHandleW(_handle, path, (uint)path.Capacity, 1);
        if (length >= path.Capacity && length <= 32768)
        {
            path.EnsureCapacity((int)length);
            length = Native.GetFinalPathNameByHandleW(_handle, path, (uint)path.Capacity, 1);
        }
        if (length == 0 || length >= path.Capacity)
            throw new IOException("Unable to establish the physical storage boundary.");
        return path.ToString();
    }

    internal VerifiedArtifactDirectory CreateScratchDirectory(string name) =>
        new(OpenScratchChild(name, DirectoryAccess(true) | DeleteAccess | WriteData, FileCreate, Native.DirectoryFile | 2 /* FILE_WRITE_THROUGH */)!);

    internal Guid ScratchId => GetScratchIdentity(_handle);

    internal void FlushScratch() => RandomAccess.FlushToDisk(_handle);

    internal VerifiedArtifactDirectory ReopenScratch(string name, Guid identity)
    {
        var handle = OpenScratchChild(name, DirectoryAccess(true) | DeleteAccess, Native.FileOpen, Native.DirectoryFile)!;
        try
        {
            CheckType(handle, directory: true);
            VerifyEntry(handle, name, identity);
            return new(handle);
        }
        catch { handle.Dispose(); throw; }
    }

    internal void RenameScratchDirectory(VerifiedArtifactDirectory parent, string digest)
    {
        if (!ArtifactRunBudget.IsDigest(digest)) throw new ArgumentException("Expected a manifest digest.", nameof(digest));

        // FILE_RENAME_INFORMATION: no replacement, a parent handle, then an inline
        // UTF-16 name (byte length, no terminator). Keep the source handle for cleanup.
        int nameOffset = 2 * IntPtr.Size + sizeof(uint);
        byte[] name = Encoding.Unicode.GetBytes(digest);
        int size = nameOffset + name.Length;
        IntPtr info = Marshal.AllocHGlobal(size);
        bool retained = false;
        try
        {
            parent._handle.DangerousAddRef(ref retained);
            Marshal.WriteIntPtr(info, IntPtr.Zero);
            Marshal.WriteIntPtr(info, IntPtr.Size, parent._handle.DangerousGetHandle());
            Marshal.WriteInt32(info, 2 * IntPtr.Size, name.Length);
            Marshal.Copy(name, 0, IntPtr.Add(info, nameOffset), name.Length);
            int status = NtSetInformationFile(_handle, out _, info, (uint)size, 10 /* FileRenameInformation */);
            if (status != 0) throw new IOException($"Unable to prepare private candidate (NTSTATUS 0x{status:X8}).");
        }
        finally
        {
            if (retained) parent._handle.DangerousRelease();
            Marshal.FreeHGlobal(info);
        }
    }

    internal FileStream CreateScratchPayload(string name, Action<Guid> register, Action? initializing = null)
    {
        var handle = OpenScratchChild(name, Native.ReadAttributes | Native.Synchronize | WriteData | DeleteAccess,
            FileCreate, Native.NonDirectoryFile)!;
        try
        {
            register(GetScratchIdentity(handle));
            initializing?.Invoke();
            return new FileStream(handle, FileAccess.Write, 4096, isAsync: false);
        }
        catch (Exception failure)
        {
            // If identity acquisition itself failed, the create handle is the only
            // safe deletion authority. Keep it alive if rollback needs a retry.
            try { DeleteScratch(handle); handle.Dispose(); }
            catch (IOException error) { failure.Data[typeof(PendingRollback)] = new PendingRollback(handle, error); }
            throw;
        }
    }

    internal sealed class PendingRollback(SafeFileHandle handle, IOException error) : IOException("Scratch rollback pending.", error)
    {
        internal void Retry()
        {
            if (handle.IsClosed) return;
            DeleteScratch(handle);
            handle.Dispose();
        }
    }

    internal void DeleteOwnedScratchPayload(string name, Guid identity)
    {
        using var handle = OpenScratchChild(name, Native.ReadAttributes | Native.Synchronize | DeleteAccess,
            Native.FileOpen, 0, allowMissing: true);
        // The name may have changed since enumeration. Verify the handle used to delete.
        if (handle is null || GetScratchIdentity(handle) != identity) return;
        CheckType(handle, directory: false);
        DeleteScratch(handle);
    }

    // A nonempty directory is not itself proof that owned bytes remain. The caller
    // inspects the pinned directory before treating this result as a safe skip.
    internal bool TryDeleteScratchDirectory() => DeleteScratch(_handle, allowNonempty: true);

    private static bool DeleteScratch(SafeFileHandle handle, bool allowNonempty = false)
    {
        byte delete = 1;
        if (SetFileInformationByHandle(handle, 4, ref delete, 1)) return true;
        int error = Marshal.GetLastWin32Error();
        if (allowNonempty && error == 145 /* ERROR_DIR_NOT_EMPTY */) return false;
        throw new IOException("Unable to remove owned private scratch.", new Win32Exception(error));
    }

    private static Guid GetScratchIdentity(SafeFileHandle handle)
    {
        if (!Native.GetFileInformationByHandleEx(handle, 18, out var info, (uint)Marshal.SizeOf<Native.FileIdInfo>()) || info.Id == Guid.Empty)
            throw new IOException("Unable to establish scratch payload identity.");
        return info.Id;
    }

    // Private callers supply one generated component. FILE_CREATE never opens a pre-existing
    // object. Denying delete sharing pins the candidate name for the lifetime of the handle.
    private SafeFileHandle? OpenScratchChild(string name, uint access, uint disposition, uint type,
        bool allowMissing = false, uint share = Native.ShareDirectory)
    {
        if (name.Length is 0 or > 255 || name is "." or ".." || name.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new IOException("Scratch name must be one path component.");

        var text = new Native.UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2 + 2) };
        var attributes = new Native.ObjectAttributes { Length = Marshal.SizeOf<Native.ObjectAttributes>(), Attributes = 0x40 };
        bool retained = false;
        try
        {
            _handle.DangerousAddRef(ref retained);
            attributes.RootDirectory = _handle.DangerousGetHandle();
            text.Buffer = Marshal.StringToHGlobalUni(name);
            attributes.ObjectName = Marshal.AllocHGlobal(Marshal.SizeOf<Native.UnicodeString>());
            Marshal.StructureToPtr(text, attributes.ObjectName, false);
            SafeFileHandle child;
            int status = Native.NtCreateFile(out child, access, ref attributes, out _, IntPtr.Zero, 0,
                share, disposition, Native.OpenReparsePoint | Native.SynchronousNonAlert | type,
                IntPtr.Zero, 0);
            if (status == 0) return child;
            child?.Dispose();
            const int objectNameNotFound = unchecked((int)0xC0000034), noSuchFile = unchecked((int)0xC000000F);
            if (allowMissing && status is objectNameNotFound or noSuchFile) return null;
            throw new IOException($"Unable to open private scratch object (NTSTATUS 0x{status:X8}).");
        }
        finally
        {
            Marshal.FreeHGlobal(attributes.ObjectName);
            Marshal.FreeHGlobal(text.Buffer);
            if (retained) _handle.DangerousRelease();
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out Native.IoStatusBlock status,
        IntPtr information, uint length, int informationClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte info, uint size);
}
