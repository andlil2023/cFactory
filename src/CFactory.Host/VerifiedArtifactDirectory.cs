using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CFactory.Host;

/// <summary>Directory handle used as the authority for opening one-component children.</summary>
internal sealed class VerifiedArtifactDirectory : IDisposable
{
    internal sealed class NotDirectoryException : IOException
    {
        internal NotDirectoryException() : base("Artifact child is not a directory.") { }
    }
    private readonly SafeFileHandle _handle;
    private readonly string _displayPath;

    private VerifiedArtifactDirectory(SafeFileHandle handle, string displayPath)
    {
        _handle = handle;
        _displayPath = displayPath;
    }

    internal static VerifiedArtifactDirectory OpenRoot(string hostAssignedPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostAssignedPath);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Verified artifact traversal requires Windows handle-relative opens.");

        var handle = Native.CreateFileW(Path.GetFullPath(hostAssignedPath), Native.GENERIC_READ,
            Native.SHARE_READ | Native.SHARE_WRITE, IntPtr.Zero,
            Native.OPEN_EXISTING, Native.FILE_FLAG_BACKUP_SEMANTICS | Native.FILE_FLAG_OPEN_REPARSE_POINT, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        try
        {
            var info = new Native.BY_HANDLE_FILE_INFORMATION();
            if (!Native.GetFileInformationByHandle(handle, out info))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.FileAttributes & Native.FILE_ATTRIBUTE_DIRECTORY) == 0 ||
                (info.FileAttributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                throw new IOException("Assigned artifact root is not a non-reparse directory.");
            return new VerifiedArtifactDirectory(handle, Path.GetFullPath(hostAssignedPath));
        }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Opens a verified child directory relative to this retained directory.</summary>
    internal VerifiedArtifactDirectory OpenChildDirectory(string component)
    {
        var child = OpenChild(component, directory: true);
        try
        {
            var displayPath = Path.Combine(_displayPath, component);
            return new VerifiedArtifactDirectory(child, displayPath);
        }
        catch
        {
            child.Dispose();
            throw;
        }
    }

    /// <summary>Opens a single child name relative to this retained directory, refusing redirection.</summary>
    internal SafeFileHandle OpenChild(string component, bool directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(component);
        if (component is "." or ".." || component.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new IOException("Child name must be one path component.");
        var nameBuffer = IntPtr.Zero;
        var attributesBuffer = IntPtr.Zero;
        SafeFileHandle child;
        int status;
        try
        {
            var name = new Native.UNICODE_STRING(component);
            nameBuffer = name.Buffer;
            var attributes = new Native.OBJECT_ATTRIBUTES(name, _handle);
            attributesBuffer = attributes.ObjectName;
            status = Native.NtCreateFile(out child, Native.GENERIC_READ | Native.FILE_READ_ATTRIBUTES | Native.SYNCHRONIZE,
                ref attributes, out _, IntPtr.Zero, 0,
                directory ? Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE : Native.FILE_SHARE_READ,
                Native.FILE_OPEN, Native.FILE_OPEN_REPARSE_POINT | Native.FILE_SYNCHRONOUS_IO_NONALERT |
                (directory ? Native.FILE_DIRECTORY_FILE : Native.FILE_NON_DIRECTORY_FILE), IntPtr.Zero, 0);
        }
        finally
        {
            if (nameBuffer != IntPtr.Zero) Marshal.FreeHGlobal(nameBuffer);
            if (attributesBuffer != IntPtr.Zero) Marshal.FreeHGlobal(attributesBuffer);
        }
        if (status == Native.STATUS_NOT_A_DIRECTORY && directory) throw new NotDirectoryException();
        if (status < 0) throw new IOException($"Unable to open artifact child (NTSTATUS 0x{status:X8}).");
        try
        {
            var info = new Native.BY_HANDLE_FILE_INFORMATION();
            if (!Native.GetFileInformationByHandle(child, out info)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if ((info.FileAttributes & Native.FILE_ATTRIBUTE_REPARSE_POINT) != 0 ||
                ((info.FileAttributes & Native.FILE_ATTRIBUTE_DIRECTORY) != 0) != directory)
                throw new IOException("Artifact child has an unexpected type or is a reparse point.");
            return child;
        }
        catch { child.Dispose(); throw; }
    }

    internal static void ValidateReturnedByteCount(ulong returnedBytes)
    {
        if (returnedBytes == 0)
            throw new IOException("Directory enumeration returned an empty successful batch before exhaustion was confirmed.");
    }

    // Enumeration is intentionally handle-based; callers receive names, never resolved paths.
    internal IEnumerable<string> EnumerateNames() => EnumerateNames((buffer, restart) =>
    {
        var status = Native.NtQueryDirectoryFile(_handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            out var io, buffer, 64 * 1024, Native.FILE_INFORMATION_CLASS.FileNamesInformation, false, IntPtr.Zero, restart);
        return (status, io.Information.ToUInt64());
    });

    // Kept injectable so status/batch transitions can be verified without timing-dependent filesystem behavior.
    internal static IEnumerable<string> EnumerateNames(Func<IntPtr, bool, (int Status, ulong ReturnedBytes)> query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var buffer = Marshal.AllocHGlobal(64 * 1024);
        try
        {
            var restart = true;
            while (true)
            {
                var result = query(buffer, restart);
                restart = false;
                if (result.Status == Native.STATUS_NO_MORE_FILES) yield break;
                if (result.Status < 0) throw new IOException($"Directory enumeration failed (NTSTATUS 0x{result.Status:X8}).");
                // STATUS_SUCCESS with no bytes is not an exhaustion signal. It can mean
                // no entry fit in the batch; fail closed rather than report partial success.
                ValidateReturnedByteCount(result.ReturnedBytes);
                if (result.ReturnedBytes > 64 * 1024) throw new IOException("Invalid directory enumeration byte count.");
                foreach (var name in ParseDirectoryBatch(buffer, checked((int)result.ReturnedBytes)))
                    yield return name;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static IEnumerable<string> ParseDirectoryBatch(IntPtr buffer, int byteCount)
    {
        if (byteCount <= 0 || byteCount > 64 * 1024)
            throw new IOException("Invalid directory enumeration byte count.");

        var offset = 0;
        while (true)
        {
            var remaining = byteCount - offset;
            if (remaining < 12) throw new IOException("Truncated directory enumeration header.");
            var record = IntPtr.Add(buffer, offset);
            var next = Marshal.ReadInt32(record);
            var length = Marshal.ReadInt32(record, 8);
            if (length < 0 || (length & 1) != 0 || length > remaining - 12)
                throw new IOException("Invalid directory entry name length.");
            var recordBytes = 12 + length;
            if (next != 0 && (next < recordBytes || next > remaining - 12))
                throw new IOException("Invalid directory enumeration record offset.");
            var name = Marshal.PtrToStringUni(IntPtr.Add(record, 12), length / 2)!;
            if (name is not "." and not "..") yield return name;
            if (next == 0) break;
            offset = checked(offset + next);
        }
    }

    public void Dispose() => _handle.Dispose();

    private static class Native
    {
        internal const uint GENERIC_READ=0x80000000, FILE_READ_ATTRIBUTES=0x80, SYNCHRONIZE=0x100000;
        internal const uint SHARE_READ=1, SHARE_WRITE=2, SHARE_DELETE=4, OPEN_EXISTING=3;
        internal const uint FILE_FLAG_BACKUP_SEMANTICS=0x02000000, FILE_FLAG_OPEN_REPARSE_POINT=0x00200000;
        internal const uint FILE_ATTRIBUTE_DIRECTORY=0x10, FILE_ATTRIBUTE_REPARSE_POINT=0x400;
        internal const uint FILE_SHARE_READ=1, FILE_SHARE_WRITE=2, FILE_SHARE_DELETE=4;
        internal const uint FILE_OPEN=1, FILE_OPEN_REPARSE_POINT=0x00200000, FILE_SYNCHRONOUS_IO_NONALERT=0x20;
        internal const uint FILE_DIRECTORY_FILE=1, FILE_NON_DIRECTORY_FILE=0x40;
        internal const int STATUS_NO_MORE_FILES=unchecked((int)0x80000006), STATUS_NOT_A_DIRECTORY=unchecked((int)0xC0000103);
        internal enum FILE_INFORMATION_CLASS { FileNamesInformation = 12 }
        [StructLayout(LayoutKind.Sequential)] internal struct IO_STATUS_BLOCK { public IntPtr Status; public UIntPtr Information; }
        [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)] internal struct UNICODE_STRING
        { public ushort Length, MaximumLength; public IntPtr Buffer; public UNICODE_STRING(string s) { Length=(ushort)(s.Length*2); MaximumLength=(ushort)(Length+2); Buffer=Marshal.StringToHGlobalUni(s); } }
        [StructLayout(LayoutKind.Sequential)] internal struct OBJECT_ATTRIBUTES
        { public int Length; public IntPtr RootDirectory; public IntPtr ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService;
          public OBJECT_ATTRIBUTES(UNICODE_STRING n, SafeFileHandle root) { Length=Marshal.SizeOf<OBJECT_ATTRIBUTES>(); RootDirectory=root.DangerousGetHandle(); ObjectName=IntPtr.Zero; Attributes=0x40; SecurityDescriptor=SecurityQualityOfService=IntPtr.Zero; var buffer=Marshal.AllocHGlobal(Marshal.SizeOf<UNICODE_STRING>()); try { Marshal.StructureToPtr(n,buffer,false); ObjectName=buffer; } catch { Marshal.FreeHGlobal(buffer); throw; } } }
        [StructLayout(LayoutKind.Sequential)] internal struct BY_HANDLE_FILE_INFORMATION { public uint FileAttributes; public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime,LastAccessTime,LastWriteTime; public uint VolumeSerialNumber,FileSizeHigh,FileSizeLow,NumberOfLinks,FileIndexHigh,FileIndexLow; }
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)] internal static extern SafeFileHandle CreateFileW(string path,uint access,uint share,IntPtr security,uint creation,uint flags,IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)] [return:MarshalAs(UnmanagedType.Bool)] internal static extern bool GetFileInformationByHandle(SafeFileHandle h,out BY_HANDLE_FILE_INFORMATION info);
        [DllImport("ntdll.dll")] internal static extern int NtCreateFile(out SafeFileHandle handle,uint access,ref OBJECT_ATTRIBUTES attributes,out IO_STATUS_BLOCK status,IntPtr allocation,uint fileAttributes,uint share,uint disposition,uint options,IntPtr ea,uint eaLength);
        [DllImport("ntdll.dll")] internal static extern int NtQueryDirectoryFile(SafeFileHandle handle,IntPtr evt,IntPtr apc,IntPtr context,out IO_STATUS_BLOCK status,IntPtr buffer,uint length,FILE_INFORMATION_CLASS cls,[MarshalAs(UnmanagedType.Bool)]bool single,IntPtr name,[MarshalAs(UnmanagedType.Bool)]bool restart);
    }
}
