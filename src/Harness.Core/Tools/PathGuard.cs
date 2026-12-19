using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Harness.Core.Model;

namespace Harness.Core.Tools;

/// <summary>
/// Resolves a model-supplied path against the agent's granted directories. Rejects forms that cannot
/// be handled safely (UNC, device paths, alternate data streams, reserved names, reparse points) and
/// re-checks the real path of the opened handle to catch a link swapped in between check and open.
/// </summary>
[SupportedOSPlatform("windows")]
public static class PathGuard
{
    private static readonly string[] Reserved = ["CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3"];

    /// <summary>A permitted path: the deciding folder rule and its access (Allow or Ask, never Deny).</summary>
    public sealed record Resolved(string FullPath, FolderRule Grant, Access Access);

    private const string OutsideGrants = "Путь вне разрешённых каталогов.";

    public static Resolved Resolve(string input, IReadOnlyList<FolderRule> grants, Need need)
    {
        RejectUnsafeForm(input);
        Resolved resolved;
        if (Path.IsPathFullyQualified(input))
        {
            var (ok, denial) = Check(Normalize(input), grants, need);
            resolved = ok ?? throw HarnessException.Denied(denial!);
        }
        else
        {
            // A relative path is tried against every grant and must lead to exactly one permitted place.
            var checks = grants.Select(g => Normalize(Path.Combine(Normalize(g.Path), input)))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(full => Check(full, grants, need))
                .ToList();
            var allowed = checks.Where(c => c.Ok is not null).Select(c => c.Ok!).ToList();
            if (allowed.Count > 1)
                allowed = allowed.Where(r => File.Exists(r.FullPath) || Directory.Exists(r.FullPath)).ToList();
            if (allowed.Count > 1 || allowed.Count == 0 && checks.Count(c => c.Ok is not null) > 1)
                throw HarnessException.Invalid("Относительный путь подходит к нескольким разрешённым каталогам: укажите полный путь.");
            if (allowed.Count == 0)
                throw HarnessException.Denied(checks.Select(c => c.Denial).FirstOrDefault(d => d != OutsideGrants) ?? OutsideGrants);
            resolved = allowed[0];
        }
        RejectReparsePoints(Normalize(resolved.Grant.Path), resolved.FullPath);
        return resolved;
    }

    /// <summary>The most specific grant containing the path decides: a narrower grant may restrict a wider one.</summary>
    private static (Resolved? Ok, string? Denial) Check(string full, IReadOnlyList<FolderRule> grants, Need need)
    {
        var grant = grants.Where(g => IsInside(Normalize(g.Path), full)).OrderByDescending(g => Normalize(g.Path).Length).FirstOrDefault();
        if (grant is null)
            return (null, OutsideGrants);
        var access = grant.For(need);
        if (access == Access.Deny)
            return (null, need switch
            {
                Need.Write => "Нет права записи в этот каталог.",
                Need.Delete => "Нет права удаления в этом каталоге.",
                _ => "Нет права чтения этого каталога.",
            });
        return (new Resolved(full, grant, access), null);
    }

    /// <summary>The rule deciding a path without throwing: the most specific folder, or null outside all folders.</summary>
    public static FolderRule? RuleFor(string fullPath, IReadOnlyList<FolderRule> grants) =>
        grants.Where(g => IsInside(Normalize(g.Path), fullPath)).OrderByDescending(g => Normalize(g.Path).Length).FirstOrDefault();

    public static bool IsInside(string root, string full) =>
        string.Equals(root, full, StringComparison.OrdinalIgnoreCase)
        || full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Validates a directory the user grants: absolute local path, existing, no reparse point.</summary>
    public static string ValidateGrantRoot(string path)
    {
        RejectUnsafeForm(path);
        if (!Path.IsPathFullyQualified(path))
            throw HarnessException.Invalid("Нужен полный путь к каталогу.");
        var full = Normalize(path);
        if (!Directory.Exists(full))
            throw HarnessException.Invalid($"Каталог не существует: {full}");
        if (new DirectoryInfo(full).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw HarnessException.Invalid("Каталог является ссылкой (symlink/junction): выдайте исходный каталог.");
        return full;
    }

    /// <summary>The opened object must be the requested path, not a newly inserted link to another object.</summary>
    /// <remarks>
    /// The handle's final path is compared with the expected path mapped through the grant root's own final
    /// path, so subst and mapped drives (whose final path names the real volume) keep working.
    /// </remarks>
    public static void VerifyHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string root, string expectedPath) =>
        VerifyHandle(handle, Normalize(root), RootFinalPath(Normalize(root)), expectedPath);

    /// <summary>Final path of a grant root; callers verifying many handles under one root compute it once.</summary>
    public static string RootReal(string root) => RootFinalPath(Normalize(root));

    /// <summary>The same check with the root's final path computed once by the caller (search, listing).</summary>
    public static void VerifyHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, string normalizedRoot, string rootReal, string expectedPath)
    {
        var normalizedReal = Normalize(FinalPath(handle));
        var expected = Normalize(expectedPath);
        if (!IsInside(normalizedRoot, expected))
            throw HarnessException.Denied("Путь вне разрешённого каталога.");
        var relative = Path.GetRelativePath(normalizedRoot, expected);
        var expectedReal = relative == "." ? rootReal : Normalize(Path.Combine(rootReal, relative));
        if (!IsInside(rootReal, normalizedReal)
            || !string.Equals(normalizedReal, expectedReal, StringComparison.OrdinalIgnoreCase))
            throw HarnessException.Denied("Путь был подменён ссылкой во время операции: доступ запрещён.");
    }

    /// <summary>Final path of the grant root itself. The root is opened as is, never through a link it may have become.</summary>
    private static string RootFinalPath(string root)
    {
        using var handle = CreateFileW(root, ReadAttributes, ShareAll, IntPtr.Zero, OpenExisting,
            BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
            throw new IOException("Не удалось открыть разрешённый каталог.", new Win32Exception(Marshal.GetLastWin32Error()));
        // FILE_BASIC_INFO.FileAttributes at offset 32. See Microsoft FILE_BASIC_INFO.
        var info = new byte[40];
        if (!GetFileInformationByHandleEx(handle, 0, info, (uint)info.Length))
            throw new IOException("Не удалось проверить атрибуты разрешённого каталога.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        if (((FileAttributes)BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(32))).HasFlag(FileAttributes.ReparsePoint))
            throw HarnessException.Denied("Разрешённый каталог стал ссылкой: доступ запрещён.");
        return Normalize(FinalPath(handle));
    }

    /// <summary>Reject files with another hard-link name, which may be outside the granted root.</summary>
    public static void VerifySingleLink(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        // FILE_STANDARD_INFO.NumberOfLinks at offset 16. See Microsoft FILE_STANDARD_INFO.
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(handle, 1, info, (uint)info.Length))
            throw new IOException("Не удалось проверить число ссылок файла.",
                new Win32Exception(Marshal.GetLastWin32Error()));
        if (BinaryPrimitives.ReadUInt32LittleEndian(info.AsSpan(16)) != 1)
            throw HarnessException.Denied("Файл имеет жёсткие ссылки: его другие имена могут быть вне разрешённого каталога.");
    }

    private static void RejectUnsafeForm(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input.Length > 1000)
            throw HarnessException.Invalid("Пустой или слишком длинный путь.");
        if (input.StartsWith(@"\\", StringComparison.Ordinal) || input.StartsWith("//", StringComparison.Ordinal))
            throw HarnessException.Denied("UNC и device-пути (\\\\server, \\\\?\\, \\\\.\\) не поддерживаются.");
        if (input.IndexOfAny(['*', '?', '"', '<', '>', '|', '\0']) >= 0)
            throw HarnessException.Invalid("Недопустимые символы в пути.");
        var colon = input.IndexOf(':');
        if (colon >= 0 && !(colon == 1 && char.IsAsciiLetter(input[0])) || input.IndexOf(':', colon + 1) >= 0)
            throw HarnessException.Denied("Альтернативные потоки NTFS (path:stream) не поддерживаются.");
        foreach (var part in input.Split('\\', '/'))
        {
            if (part.Length == 0 || part == "." || part == "..")
                continue;
            var name = part.Split('.')[0].TrimEnd(' ');
            if (Reserved.Contains(name, StringComparer.OrdinalIgnoreCase))
                throw HarnessException.Denied($"Зарезервированное имя устройства: {part}.");
            if (part.EndsWith('.') || part.EndsWith(' '))
                throw HarnessException.Invalid("Имена с точкой или пробелом в конце не поддерживаются.");
        }
    }

    /// <summary>No component between the root and the target may be a symlink or junction.</summary>
    private static void RejectReparsePoints(string root, string full)
    {
        var current = root;
        var rest = full.Length > root.Length ? full[(root.Length + 1)..] : "";
        if (Directory.Exists(root) && new DirectoryInfo(root).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw HarnessException.Denied("Разрешённый каталог стал ссылкой: доступ запрещён.");
        foreach (var part in rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw HarnessException.Denied("Путь проходит через symlink или junction: доступ запрещён.");
        }
    }

    private static string FinalPath(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (n > buffer.Length)
        {
            // Too small: n is the required size including the terminating null.
            buffer = new char[n];
            n = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        if (n == 0 || n >= buffer.Length)
            throw new IOException("Не удалось получить настоящий путь файла.", new Win32Exception(Marshal.GetLastWin32Error()));
        var s = new string(buffer, 0, (int)n);
        return s.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + s[8..] : s.StartsWith(@"\\?\", StringComparison.Ordinal) ? s[4..] : s;
    }

    private const uint ReadAttributes = 0x00000080;
    private const uint ShareAll = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string path, uint desiredAccess, uint shareMode,
        IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    // Classic DllImport: the source generator does not marshal [Out] char[] buffers.
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(Microsoft.Win32.SafeHandles.SafeFileHandle handle,
        int infoClass, [Out] byte[] buffer, uint bufferSize);
}
