using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace CFactory.Host;

/// <summary>Authority for opening one component at a time, never a reconstructed child path.</summary>
internal sealed partial class VerifiedArtifactDirectory : IDisposable
{
    internal readonly record struct Entry(string Name, Guid FileId);
    internal sealed class NotDirectoryException() : IOException("Artifact child is not a directory.");

    private readonly SafeFileHandle _handle;
    private List<SafeFileHandle>? _ancestors;

    private VerifiedArtifactDirectory(SafeFileHandle handle) => _handle = handle;

    internal static VerifiedArtifactDirectory OpenRoot(string hostAssignedPath) => OpenRoot(hostAssignedPath, ResolveDrive);

    internal static string ResolveDrive(string drive)
    {
        var target = new StringBuilder(1024);
        if (Native.QueryDosDeviceW(drive, target, target.Capacity) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        return target.ToString();
    }

    internal static VerifiedArtifactDirectory OpenRoot(string hostAssignedPath, Func<string, string> resolveDrive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostAssignedPath);
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Verified artifact traversal requires Windows handle-relative opens.");

        // The host supplies an absolute local path. Extended paths have literal components:
        // never feed the prefix-stripped spelling to DOS normalization or resolve it against CWD.
        var extended = hostAssignedPath.StartsWith(@"\\?\", StringComparison.Ordinal);
        var path = extended ? hostAssignedPath[4..] : hostAssignedPath.Replace('/', '\\');
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.Contains('/'))
            throw new IOException("Artifact root must use a local DOS drive path.");
        var components = path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (components.Any(c => c is "." or ".." || (!extended && c[^1] is '.' or ' ')))
            throw new IOException("Ambiguous artifact root component.");

        // Resolve the drive exactly once. Opening the captured device directly avoids a second
        // lookup of a possibly remapped letter. Reject SUBST, network and nested device targets.
        var volume = VolumePath(resolveDrive(path[..2]));
        var handle = Native.CreateFileW(volume, DirectoryAccess(components.Length == 0), Native.ShareDirectory,
            IntPtr.Zero, 3, Native.BackupSemantics | Native.OpenReparsePoint, IntPtr.Zero);
        var ancestors = new List<SafeFileHandle>();
        try
        {
            if (handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            CheckType(handle, directory: true);
            var current = new VerifiedArtifactDirectory(handle);
            for (var i = 0; i < components.Length; i++)
            {
                var next = current.OpenChild(components[i], true, enumerationAccess: i == components.Length - 1);
                ancestors.Add(handle);
                handle = next;
                current = new VerifiedArtifactDirectory(handle);
            }
            // Deny delete sharing on the entire chain until traversal finishes.
            current._ancestors = ancestors;
            return current;
        }
        catch
        {
            handle.Dispose();
            foreach (var ancestor in ancestors) ancestor.Dispose();
            throw;
        }
    }

    private static string VolumePath(string device)
    {
        const string prefix = @"\Device\HarddiskVolume";
        if (!device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || device.Length == prefix.Length ||
            !device[prefix.Length..].All(char.IsAsciiDigit))
            throw new IOException("Artifact root must be on a local disk volume.");
        return @"\\?\GLOBALROOT" + device + @"\";
    }

    private static uint DirectoryAccess(bool list) => Native.ReadAttributes | Native.Synchronize |
        Native.Traverse | (list ? Native.ListDirectory : 0);

    internal VerifiedArtifactDirectory OpenChildDirectory(string component, Guid? expectedId = null) =>
        new(OpenChild(component, directory: true, expectedId));

    internal SafeFileHandle OpenChild(string component, bool directory, Guid? expectedId = null, bool enumerationAccess = true)
    {
        if (string.IsNullOrEmpty(component) || component is "." or ".." || component.Length > 32766 ||
            component.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            throw new IOException("Child name must be one path component.");

        var name = new Native.UnicodeString
        {
            Length = (ushort)(component.Length * 2), MaximumLength = (ushort)(component.Length * 2 + 2)
        };
        var attributes = new Native.ObjectAttributes { Length = Marshal.SizeOf<Native.ObjectAttributes>(), Attributes = 0x40 };
        var retained = false;
        SafeFileHandle child;
        int status;
        try
        {
            _handle.DangerousAddRef(ref retained);
            attributes.RootDirectory = _handle.DangerousGetHandle();
            name.Buffer = Marshal.StringToHGlobalUni(component);
            attributes.ObjectName = Marshal.AllocHGlobal(Marshal.SizeOf<Native.UnicodeString>());
            Marshal.StructureToPtr(name, attributes.ObjectName, false);
            var access = directory ? DirectoryAccess(enumerationAccess) : Native.ReadAttributes | Native.Synchronize | Native.ReadData;
            status = Native.NtCreateFile(out child, access, ref attributes, out _, IntPtr.Zero, 0,
                directory ? Native.ShareDirectory : Native.ShareRead, Native.FileOpen,
                Native.OpenReparsePoint | Native.SynchronousNonAlert | (directory ? Native.DirectoryFile : Native.NonDirectoryFile),
                IntPtr.Zero, 0);
        }
        finally
        {
            Marshal.FreeHGlobal(attributes.ObjectName);
            Marshal.FreeHGlobal(name.Buffer);
            if (retained) _handle.DangerousRelease();
        }
        if (status != 0)
        {
            child?.Dispose();
            if (directory && status == Native.NotDirectory) throw new NotDirectoryException();
            throw new IOException($"Unable to open artifact child (NTSTATUS 0x{status:X8}).");
        }
        try
        {
            CheckType(child, directory);
            if (expectedId is { } id) VerifyEntry(child, component, id);
            return child;
        }
        catch { child.Dispose(); throw; }
    }

    private static void CheckType(SafeFileHandle handle, bool directory)
    {
        if (!Native.GetFileInformationByHandle(handle, out var info)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("Artifact child has an unexpected type or is a reparse point.");
    }

    private static void VerifyEntry(SafeFileHandle child, string name, Guid expectedId)
    {
        // FileIdInfo and FileIdExtdDirectoryInformation use the same opaque 128-bit identifier.
        // The relative open cannot cross volumes. Also check the normalized long component:
        // the same object might have been renamed and still be reachable via its DOS alias.
        if (!Native.GetFileInformationByHandleEx(child, 18, out var info, (uint)Marshal.SizeOf<Native.FileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (expectedId == Guid.Empty || info.Id != expectedId)
            throw new IOException("Artifact entry identity changed after enumeration.");
        var path = new StringBuilder(512);
        var length = Native.GetFinalPathNameByHandleW(child, path, (uint)path.Capacity, 4); // normalized, no volume prefix
        if (length >= path.Capacity && length <= 32768)
        {
            path.EnsureCapacity((int)length);
            length = Native.GetFinalPathNameByHandleW(child, path, (uint)path.Capacity, 4);
        }
        if (length == 0 || length >= path.Capacity || !string.Equals(Path.GetFileName(path.ToString()), name, StringComparison.Ordinal))
            throw new IOException("Artifact entry spelling changed after enumeration.");
    }

    private const int BatchSize = 64 * 1024;
    internal IEnumerable<Entry> EnumerateEntries() => EnumerateEntries((buffer, restart) =>
    {
        var status = Native.NtQueryDirectoryFile(_handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
            out var io, buffer, BatchSize, 60 /* FileIdExtdDirectoryInformation */, false, IntPtr.Zero, restart);
        return (status, io.Information.ToUInt64());
    });

    internal static IEnumerable<Entry> EnumerateEntries(Func<IntPtr, bool, (int Status, ulong ReturnedBytes)> query)
    {
        var buffer = Marshal.AllocHGlobal(BatchSize);
        try
        {
            var restart = true;
            while (true)
            {
                var result = query(buffer, restart);
                restart = false;
                if (result.Status == Native.NoMoreFiles) yield break;
                if (result.Status != 0) throw new IOException($"Directory enumeration failed (NTSTATUS 0x{result.Status:X8}).");
                if (result.ReturnedBytes is 0 or > BatchSize) throw new IOException("Invalid directory enumeration byte count.");
                foreach (var entry in ParseDirectoryBatch(buffer, (int)result.ReturnedBytes)) yield return entry;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static IEnumerable<Entry> ParseDirectoryBatch(IntPtr buffer, int byteCount)
    {
        // FILE_ID_EXTD_DIR_INFORMATION: FileNameLength at 60, FileId at 72, FileName at 88.
        const int header = 88;
        if (byteCount is <= 0 or > BatchSize) throw new IOException("Invalid directory enumeration byte count.");
        var offset = 0;
        while (true)
        {
            var remaining = byteCount - offset;
            if (remaining < header) throw new IOException("Truncated directory enumeration header.");
            var record = IntPtr.Add(buffer, offset);
            var next = Marshal.ReadInt32(record);
            var length = Marshal.ReadInt32(record, 60);
            if (length <= 0 || (length & 1) != 0 || length > remaining - header)
                throw new IOException("Invalid directory entry name length.");
            if (next != 0 && (next < header + length || (next & 7) != 0 || next > remaining - header))
                throw new IOException("Invalid directory enumeration record offset.");
            var name = Marshal.PtrToStringUni(IntPtr.Add(record, header), length / 2)!;
            if (name is not "." and not "..") yield return new Entry(name, Marshal.PtrToStructure<Guid>(IntPtr.Add(record, 72)));
            if (next == 0) yield break;
            offset += next;
        }
    }

    public void Dispose()
    {
        _handle.Dispose();
        if (_ancestors is null) return;
        for (var i = _ancestors.Count - 1; i >= 0; i--) _ancestors[i].Dispose();
    }

    internal static class Native
    {
        internal const uint ReadData = 1, ListDirectory = 1, Traverse = 0x20, ReadAttributes = 0x80, Synchronize = 0x100000;
        internal const uint ShareRead = 1, ShareDirectory = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        internal const uint FileOpen = 1, SynchronousNonAlert = 0x20, DirectoryFile = 1, NonDirectoryFile = 0x40;
        internal const int NoMoreFiles = unchecked((int)0x80000006), NotDirectory = unchecked((int)0xC0000103);

        [StructLayout(LayoutKind.Sequential)] internal struct IoStatusBlock { public IntPtr Status; public UIntPtr Information; }
        [StructLayout(LayoutKind.Sequential)] internal struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)] internal struct ObjectAttributes
        {
            public int Length;
            public IntPtr RootDirectory, ObjectName;
            public uint Attributes;
            public IntPtr SecurityDescriptor, SecurityQualityOfService;
        }
        [StructLayout(LayoutKind.Sequential)] internal struct FileIdInfo { public ulong VolumeSerial; public Guid Id; }
        [StructLayout(LayoutKind.Sequential)] internal struct FileInfo
        {
            public FileAttributes Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME Creation, LastAccess, LastWrite;
            public uint VolumeSerial, SizeHigh, SizeLow, NumberOfLinks, IndexHigh, IndexLow;
        }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, int max);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfo info);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdInfo info, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);
        [DllImport("ntdll.dll")]
        internal static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
            out IoStatusBlock status, IntPtr allocation, uint fileAttributes, uint share, uint disposition, uint options, IntPtr ea, uint eaLength);
        [DllImport("ntdll.dll")]
        internal static extern int NtQueryDirectoryFile(SafeFileHandle handle, IntPtr evt, IntPtr apc, IntPtr context,
            out IoStatusBlock status, IntPtr buffer, uint length, int cls, [MarshalAs(UnmanagedType.U1)] bool single,
            IntPtr name, [MarshalAs(UnmanagedType.U1)] bool restart);
    }
}
