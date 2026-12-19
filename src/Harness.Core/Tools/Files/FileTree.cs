using System.Runtime.Versioning;
using Harness.Core.Model;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools.Files;

/// <summary>
/// Read-only walk over the granted folders for fs_list/fs_search without copying anything: every directory
/// and file is opened as a handle and checked against its real path, links are never followed, a narrower
/// folder rule with Read=Deny and the protected application folders are skipped. Grant roots' final paths
/// are computed once per walk.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FileTree(IReadOnlyList<FolderRule> rules, Func<string, bool> isProtected)
{
    /// <summary>Bulky folders skipped by search unless the search root is inside them. Not an ACL.</summary>
    public static readonly IReadOnlySet<string> SearchExclusions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".git", "node_modules", "bin", "obj", "dist" };

    private readonly Dictionary<string, string> _rootReal = new(StringComparer.OrdinalIgnoreCase);

    public sealed record Entry(string Name, string FullPath, bool Directory, long? Size, bool Link);

    public bool CanRead(string fullPath) => !isProtected(fullPath) && PathGuard.RuleFor(fullPath, rules) is { Read: not Access.Deny };

    /// <summary>Entries of one directory sorted by name; unreadable children (deny rules, protected data) are left out.</summary>
    public IReadOnlyList<Entry> List(string directory, int maxEntries, out bool truncated)
    {
        var rule = PathGuard.RuleFor(directory, rules);
        if (rule is not { Read: not Access.Deny } || isProtected(directory))
            throw HarnessException.Denied("Нет права чтения этого каталога.");
        using var handle = Ntfs.Open(directory, Ntfs.ListDirectory | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete, directory: true);
        Verify(handle, rule, directory);
        if (Ntfs.Attributes(handle).HasFlag(FileAttributes.ReparsePoint))
            throw HarnessException.Denied("Каталог является ссылкой (junction/symlink): доступ запрещён.");
        var (raw, more) = SafeDirectoryListing.ReadHandle(handle, maxEntries);
        truncated = more;
        return raw.Select(e => new Entry(e.Name, Path.Combine(directory, e.Name), e.Dir, e.Size, e.Link))
            .Where(e => CanRead(e.FullPath))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Opens a file for reading through a verified handle; links and multi-name (hardlinked) files are refused.</summary>
    public SafeFileHandle OpenFile(string fullPath)
    {
        var rule = PathGuard.RuleFor(fullPath, rules);
        if (rule is not { Read: not Access.Deny } || isProtected(fullPath))
            throw HarnessException.Denied("Нет права чтения этого файла.");
        var handle = Ntfs.Open(fullPath, Ntfs.GenericRead | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete);
        try
        {
            Verify(handle, rule, fullPath);
            var attributes = Ntfs.Attributes(handle);
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
                throw HarnessException.Denied("Файл является ссылкой: чтение запрещено.");
            if (attributes.HasFlag(FileAttributes.Directory))
                throw HarnessException.Invalid("По этому пути находится каталог.");
            PathGuard.VerifySingleLink(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private void Verify(SafeFileHandle handle, FolderRule rule, string expected)
    {
        var root = PathGuard.Normalize(rule.Path);
        if (!_rootReal.TryGetValue(root, out var real))
            _rootReal[root] = real = PathGuard.RootReal(root);
        PathGuard.VerifyHandle(handle, root, real, expected);
    }
}
