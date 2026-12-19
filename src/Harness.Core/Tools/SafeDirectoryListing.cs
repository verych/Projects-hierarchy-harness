using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools;

/// <summary>Enumerates the verified directory handle, never a second lookup by a mutable path.</summary>
[SupportedOSPlatform("windows")]
internal static class SafeDirectoryListing
{
    private const uint ListDirectory = 0x0001;
    private const uint ReadAttributes = 0x0080;
    private const uint ShareReadWrite = 0x0003;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const int FileIdBothDirectoryInfo = 10;
    private const int BufferSize = 64 * 1024;
    private const int NameOffset = 104; // FILE_ID_BOTH_DIR_INFO on Windows x64
    private const int ErrorNoMoreFiles = 18;
    private const int ErrorHandleEof = 38;

    internal sealed record Entry(string Name, bool Dir, long? Size, bool Link);

    public static (IReadOnlyList<Entry> Entries, bool Truncated) Read(PathGuard.Resolved path, int limit)
    {
        using var handle = CreateFileW(path.FullPath, ListDirectory | ReadAttributes, ShareReadWrite,
            IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("Не удалось открыть каталог для чтения.", new Win32Exception(Marshal.GetLastWin32Error()));
        PathGuard.VerifyHandle(handle, path.Grant.Path, path.FullPath);
        return ReadHandle(handle, limit);
    }

    /// <summary>Lists an already opened and verified directory handle.</summary>
    public static (IReadOnlyList<Entry> Entries, bool Truncated) ReadHandle(SafeFileHandle handle, int limit)
    {
        var entries = new List<Entry>();
        var buffer = new byte[BufferSize];
        while (entries.Count <= limit)
        {
            if (!GetFileInformationByHandleEx(handle, FileIdBothDirectoryInfo, buffer, (uint)buffer.Length))
            {
                var error = Marshal.GetLastWin32Error();
                if (error is ErrorNoMoreFiles or ErrorHandleEof)
                    break;
                throw new IOException("Не удалось перечислить каталог.", new Win32Exception(error));
            }

            for (var offset = 0; ;)
            {
                if (offset > buffer.Length - NameOffset)
                    throw new IOException("Некорректная запись каталога Windows.");
                var next = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset));
                var nameBytes = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 60));
                if (nameBytes > buffer.Length - offset - NameOffset || (nameBytes & 1) != 0)
                    throw new IOException("Некорректное имя в записи каталога Windows.");
                var name = Encoding.Unicode.GetString(buffer, offset + NameOffset, (int)nameBytes);
                if (name is not ("." or ".."))
                {
                    var attributes = (FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset + 56));
                    var isDirectory = attributes.HasFlag(FileAttributes.Directory);
                    var size = BinaryPrimitives.ReadInt64LittleEndian(buffer.AsSpan(offset + 40));
                    entries.Add(new Entry(name, isDirectory, isDirectory ? null : size,
                        attributes.HasFlag(FileAttributes.ReparsePoint)));
                    if (entries.Count > limit)
                        return (entries.Take(limit).ToArray(), true);
                }
                if (next == 0)
                    break;
                if (next < NameOffset || next > buffer.Length - offset)
                    throw new IOException("Некорректный переход в записи каталога Windows.");
                offset += (int)next;
            }
        }
        return (entries, false);
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass,
        [Out] byte[] buffer, uint bufferSize);
}
