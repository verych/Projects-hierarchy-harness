using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools.Files;

/// <summary>Volume serial plus 128-bit file id: the identity of an NTFS object, independent of its name.</summary>
public readonly record struct FileIdentity(ulong Volume, string FileId)
{
    public override string ToString() => $"{Volume:X16}:{FileId}";
}

/// <summary>
/// Handle-level Win32 operations used by the file tools: open without following links, identity,
/// attributes, content version, rename and delete relative to a verified handle. Paths are only
/// used to open; every decision is made on the opened object.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class Ntfs
{
    public const uint ReadData = 0x0001;
    public const uint ListDirectory = 0x0001;
    public const uint AddFile = 0x0002;
    public const uint AddSubdirectory = 0x0004;
    public const uint ReadAttributes = 0x0080;
    public const uint WriteAttributes = 0x0100;
    public const uint Delete = 0x00010000;
    public const uint ReadControl = 0x00020000;
    public const uint WriteDac = 0x00040000;
    public const uint Synchronize = 0x00100000;
    public const uint GenericRead = 0x80000000;
    public const uint GenericWrite = 0x40000000;
    public const uint ShareRead = 1;
    public const uint ShareWrite = 2;
    public const uint ShareDelete = 4;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileBasicInfoClass = 0;
    private const int FileStandardInfoClass = 1;
    private const int FileDispositionInfoClass = 4;
    private const int FileIdInfoClass = 18;
    private const int FileRenameInformationClass = 10;
    public const int ErrorFileNotFound = 2;
    public const int ErrorPathNotFound = 3;
    public const int ErrorSharingViolation = 32;
    public const int ErrorLockViolation = 33;
    public const int ErrorFileExists = 80;
    public const int ErrorAlreadyExists = 183;

    /// <summary>Opens an existing object as is (a link is opened as the link, never followed).</summary>
    public static SafeFileHandle Open(string path, uint access, uint share, bool directory = false)
    {
        var handle = CreateFileW(path, access | Synchronize, share, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        if (handle.IsInvalid)
            throw Error("Не удалось открыть " + (directory ? "каталог" : "файл"));
        return handle;
    }

    public static SafeFileHandle? TryOpen(string path, uint access, uint share, bool directory, out int error)
    {
        var handle = CreateFileW(path, access | Synchronize, share, IntPtr.Zero, OpenExisting,
            OpenReparsePoint | (directory ? BackupSemantics : 0), IntPtr.Zero);
        error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
        if (!handle.IsInvalid)
            return handle;
        handle.Dispose();
        return null;
    }

    /// <summary>Creates a new file that must not exist yet; the name is never reused or followed.</summary>
    public static SafeFileHandle CreateNewFile(string path, uint access, uint share)
    {
        var handle = CreateFileW(path, access | Synchronize, share, IntPtr.Zero, CreateNew, OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw Error("Не удалось создать файл");
        return handle;
    }

    public static FileIdentity Identity(SafeFileHandle handle)
    {
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, info, (uint)info.Length))
            throw Error("Не удалось прочитать идентификатор файла");
        return new FileIdentity(BinaryPrimitives.ReadUInt64LittleEndian(info), Convert.ToHexString(info, 8, 16));
    }

    public static FileAttributes Attributes(SafeFileHandle handle) => (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(Basic(handle).AsSpan(32));

    public static DateTime LastWriteUtc(SafeFileHandle handle) => DateTime.FromFileTimeUtc(BinaryPrimitives.ReadInt64LittleEndian(Basic(handle).AsSpan(16)));

    /// <summary>EndOfFile, NumberOfLinks, Directory flag (FILE_STANDARD_INFO).</summary>
    public static (long Size, uint Links, bool Directory) Standard(SafeFileHandle handle)
    {
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(handle, FileStandardInfoClass, info, (uint)info.Length))
            throw Error("Не удалось прочитать сведения о файле");
        return (BinaryPrimitives.ReadInt64LittleEndian(info.AsSpan(8)), BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(16)), info[21] != 0);
    }

    /// <summary>Copies hidden/system/archive/not-indexed flags and times of the old file to its replacement.</summary>
    public static void CopyBasicInfo(SafeFileHandle from, SafeFileHandle to)
    {
        var info = Basic(from);
        var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(32))
            & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed);
        BinaryPrimitives.WriteUInt32LittleEndian(info.AsSpan(32), (uint)(attributes == 0 ? FileAttributes.Normal : attributes));
        BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(16), 0); // LastWriteTime: keep the new write time
        BinaryPrimitives.WriteInt64LittleEndian(info.AsSpan(24), 0); // ChangeTime: set by the system
        var buffer = Marshal.AllocHGlobal(info.Length);
        try
        {
            Marshal.Copy(info, 0, buffer, info.Length);
            if (!SetFileInformationByHandle(to, FileBasicInfoClass, buffer, (uint)info.Length))
                throw Error("Не удалось перенести атрибуты файла");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// An explicit (protected) DACL of the old file is carried over; an inherited one is re-inherited by
    /// the new file in the same folder anyway. Returns false when the DACL could not be read or written.
    /// </summary>
    public static bool CopyProtectedDacl(SafeFileHandle from, SafeFileHandle to)
    {
        const int seFileObject = 1;
        const uint daclInformation = 0x4;
        const uint protectedDacl = 0x80000000;
        const ushort seDaclProtected = 0x1000;
        if (GetSecurityInfo(from, seFileObject, daclInformation, IntPtr.Zero, IntPtr.Zero, out var dacl, IntPtr.Zero, out var descriptor) != 0)
            return false;
        try
        {
            if (!GetSecurityDescriptorControl(descriptor, out var control, out _))
                return false;
            if ((control & seDaclProtected) == 0)
                return true;
            return SetSecurityInfo(to, seFileObject, daclInformation | protectedDacl, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero) == 0;
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    /// <summary>SHA-256 of the whole stream plus its size, read through the open handle (streaming, bounded memory).</summary>
    public static async Task<string> VersionAsync(SafeFileHandle handle, CancellationToken ct, Action<ReadOnlyMemory<byte>>? copy = null)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        long offset = 0;
        int read;
        while ((read = await RandomAccess.ReadAsync(handle, buffer, offset, ct)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            copy?.Invoke(buffer.AsMemory(0, read));
            offset += read;
        }
        return FileVersion.Of(sha.GetHashAndReset(), offset);
    }

    /// <summary>Renames the object behind <paramref name="source"/> to a name inside the verified parent directory handle.</summary>
    public static void Rename(SafeFileHandle source, SafeFileHandle parent, string name, bool replaceIfExists)
    {
        var nameBytes = Encoding.Unicode.GetBytes(name);
        const int fileNameOffset = 20; // FILE_RENAME_INFORMATION on Windows x64
        var buffer = Marshal.AllocHGlobal(fileNameOffset + nameBytes.Length);
        try
        {
            Marshal.WriteInt32(buffer, 0, replaceIfExists ? 1 : 0);
            Marshal.WriteInt32(buffer, 4, 0);
            Marshal.WriteIntPtr(buffer, 8, parent.DangerousGetHandle());
            Marshal.WriteInt32(buffer, 16, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, IntPtr.Add(buffer, fileNameOffset), nameBytes.Length);
            // Win32 SetFileInformationByHandle rejects a non-null RootDirectory; the native call takes the verified handle.
            var status = NtSetInformationFile(source, out _, buffer, (uint)(fileNameOffset + nameBytes.Length), FileRenameInformationClass);
            if (status < 0)
                throw new NtfsStatusException(status, $"Не удалось переименовать (NTSTATUS 0x{status:X8}).");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Marks the opened object for deletion; it disappears when the last handle closes. Never by path.</summary>
    public static void MarkDelete(SafeFileHandle handle)
    {
        var buffer = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.WriteByte(buffer, 1);
            if (!SetFileInformationByHandle(handle, FileDispositionInfoClass, buffer, 1))
                throw Error("Не удалось удалить");
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public static bool IsSharingViolation(Exception ex) => ex is IOException { InnerException: Win32Exception { NativeErrorCode: ErrorSharingViolation or ErrorLockViolation } }
        || ex is NtfsStatusException { Status: unchecked((int)0xC0000043) }; // STATUS_SHARING_VIOLATION

    public static IOException Error(string message)
    {
        var code = Marshal.GetLastWin32Error();
        return new IOException($"{message} (Win32 {code})", new Win32Exception(code));
    }

    private static byte[] Basic(SafeFileHandle handle)
    {
        var info = new byte[40];
        if (!GetFileInformationByHandleEx(handle, FileBasicInfoClass, info, (uint)info.Length))
            throw Error("Не удалось прочитать атрибуты");
        return info;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, [Out] byte[] buffer, uint bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass, IntPtr info, uint infoSize);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock statusBlock, IntPtr info, uint infoSize, int infoClass);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo, IntPtr owner, IntPtr group,
        out IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint SetSecurityInfo(SafeFileHandle handle, int objectType, uint securityInfo, IntPtr owner, IntPtr group,
        IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorControl(IntPtr descriptor, out ushort control, out uint revision);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }
}

public sealed class NtfsStatusException(int status, string message) : IOException(message)
{
    public int Status { get; } = status;
}

/// <summary>Content version: SHA-256 and size. "absent" is the version of a missing object.</summary>
public static class FileVersion
{
    public const string Absent = "absent";

    public static string Of(byte[] sha256, long size) => $"sha256:{Convert.ToHexString(sha256)}:{size}";

    public static string Of(ReadOnlySpan<byte> content) => Of(SHA256.HashData(content), content.Length);

    public static bool TryParse(string version, out string hash, out long size)
    {
        hash = "";
        size = 0;
        var parts = version.Split(':');
        if (parts is not ["sha256", var h, var s] || h.Length != 64 || !long.TryParse(s, out size))
            return false;
        hash = h;
        return true;
    }
}
