using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools.Files;

/// <summary>Test hooks at the exact points of a change, for race and crash tests.</summary>
public sealed class FileHooks
{
    public Action? AfterParentVerified { get; set; }
    public Action<string>? AfterTempVerified { get; set; }
    /// <summary>After the version check and backup, right before the object is touched.</summary>
    public Action<string>? BeforePublish { get; set; }
}

/// <summary>
/// One short change of one file (plan 18.4). Order: verified parent handle (cannot be renamed while held),
/// target handle without FILE_SHARE_WRITE/DELETE (external writers and renames are refused, not raced),
/// version and identity read through that handle, backup, then publication: the old object is renamed to a
/// hidden name, the new content takes the name without replacing, and only then the old one is deleted.
/// A name created by someone else in between makes the publication fail and the old object return.
/// Locks are held only for this call, never while the model answers or a user decides.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class FileChange : IDisposable
{
    private FileChange(PathGuard.Resolved path, SafeFileHandle parent, SafeFileHandle? target)
    {
        Path = path;
        Parent = parent;
        Target = target;
    }

    public PathGuard.Resolved Path { get; }
    public SafeFileHandle Parent { get; }
    public SafeFileHandle? Target { get; }
    public bool Exists => Target is not null;
    public string Name => System.IO.Path.GetFileName(Path.FullPath);

    public static FileChange Open(PathGuard.Resolved path, FileHooks? hooks = null, bool allowReadOnly = false)
    {
        var parentPath = System.IO.Path.GetDirectoryName(path.FullPath)
            ?? throw HarnessException.Invalid("У пути нет родительского каталога.");
        if (!Directory.Exists(parentPath))
            throw HarnessException.Invalid("Родительский каталог не существует. Создайте его через fs_mkdir.");
        // No FILE_SHARE_DELETE: the verified parent cannot be renamed or replaced while this change runs.
        var parent = Ntfs.Open(parentPath, Ntfs.AddFile | Ntfs.AddSubdirectory | Ntfs.ReadAttributes | Ntfs.ListDirectory,
            Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
        try
        {
            PathGuard.VerifyHandle(parent, path.Grant.Path, parentPath);
            if (Ntfs.Attributes(parent).HasFlag(FileAttributes.ReparsePoint))
                throw HarnessException.Denied("Родительский каталог стал ссылкой: доступ запрещён.");
            hooks?.AfterParentVerified?.Invoke();
            var target = Ntfs.TryOpen(path.FullPath, Ntfs.GenericRead | Ntfs.Delete | Ntfs.ReadControl | Ntfs.ReadAttributes,
                Ntfs.ShareRead, directory: false, out var error);
            if (target is null)
            {
                if (error is Ntfs.ErrorFileNotFound or Ntfs.ErrorPathNotFound)
                    return new FileChange(path, parent, null);
                if (error is Ntfs.ErrorSharingViolation or Ntfs.ErrorLockViolation)
                    throw HarnessException.Busy("Файл сейчас открыт другим процессом на запись или удаление. Повторите позже.");
                if (error == 5 && Directory.Exists(path.FullPath))
                    throw HarnessException.Invalid("По этому пути находится каталог, а не файл.");
                throw new IOException($"Не удалось открыть файл (Win32 {error}).");
            }
            try
            {
                Verify(target, path, allowReadOnly);
            }
            catch
            {
                target.Dispose();
                throw;
            }
            return new FileChange(path, parent, target);
        }
        catch
        {
            parent.Dispose();
            throw;
        }
    }

    public Task<string> VersionAsync(CancellationToken ct, Action<ReadOnlyMemory<byte>>? copy = null) =>
        Target is null ? Task.FromResult(FileVersion.Absent) : Ntfs.VersionAsync(Target, ct, copy);

    public FileIdentity? Identity => Target is null ? null : Ntfs.Identity(Target);

    public long Size => Target is null ? 0 : Ntfs.Standard(Target).Size;

    public async Task<byte[]> ReadAllAsync(long maxBytes, CancellationToken ct)
    {
        if (Target is null)
            return [];
        var size = Ntfs.Standard(Target).Size;
        if (size > maxBytes)
            throw HarnessException.Invalid($"Файл больше {maxBytes / (1024 * 1024)} МБ: операция над ним целиком не поддерживается.");
        var buffer = new byte[size];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await RandomAccess.ReadAsync(Target, buffer.AsMemory(total), total, ct);
            if (read == 0)
                break;
            total += read;
        }
        return buffer[..total];
    }

    /// <summary>
    /// Publishes new content. Throws <see cref="ToolNotExecutedException"/> when nothing changed; any
    /// other exception after the old object was moved aside leaves the outcome for reconciliation.
    /// </summary>
    public Task<long> PublishAsync(ReadOnlyMemory<byte> content, CancellationToken ct, FileHooks? hooks = null) =>
        PublishAsync(async (temp, token) =>
        {
            await RandomAccess.WriteAsync(temp, content, 0, token);
            return content.Length;
        }, ct, hooks);

    /// <summary>Same publication with the new content streamed by <paramref name="write"/> into the verified temporary file.</summary>
    public async Task<long> PublishAsync(Func<SafeFileHandle, CancellationToken, Task<long>> write, CancellationToken ct, FileHooks? hooks = null)
    {
        var tempPath = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path.FullPath)!, $".hh-tmp-{Guid.NewGuid():N}");
        // No FILE_SHARE_DELETE: nobody can move the verified temporary file out of the grant before publication.
        using var temp = Ntfs.CreateNewFile(tempPath, Ntfs.GenericWrite | Ntfs.Delete | Ntfs.ReadAttributes | Ntfs.WriteAttributes | Ntfs.WriteDac,
            Ntfs.ShareRead | Ntfs.ShareWrite);
        var published = false;
        try
        {
            PathGuard.VerifyHandle(temp, Path.Grant.Path, tempPath);
            hooks?.AfterTempVerified?.Invoke(tempPath);
            var written = await write(temp, ct);
            RandomAccess.FlushToDisk(temp);
            if (Target is not null)
            {
                Ntfs.CopyBasicInfo(Target, temp);
                if (!Ntfs.CopyProtectedDacl(Target, temp))
                    throw new ToolNotExecutedException("Не удалось перенести права доступа файла: замена отменена.");
            }
            ct.ThrowIfCancellationRequested(); // the last point where cancellation is still "nothing changed"
            hooks?.BeforePublish?.Invoke(Path.FullPath);
            if (Target is null)
            {
                try
                {
                    Ntfs.Rename(temp, Parent, Name, replaceIfExists: false);
                }
                catch (IOException ex)
                {
                    throw new ToolNotExecutedException("Файл с таким именем появился во время записи: перезапись запрещена (Conflict).", ex);
                }
            }
            else
            {
                var aside = $".hh-old-{Guid.NewGuid():N}";
                try
                {
                    Ntfs.Rename(Target, Parent, aside, replaceIfExists: false);
                }
                catch (IOException ex)
                {
                    throw new ToolNotExecutedException("Файл используется другим процессом: замена не выполнена.", ex);
                }
                try
                {
                    Ntfs.Rename(temp, Parent, Name, replaceIfExists: false);
                }
                catch (IOException ex)
                {
                    try
                    {
                        Ntfs.Rename(Target, Parent, Name, replaceIfExists: false);
                    }
                    catch (IOException)
                    {
                        throw new IOException($"Имя файла занято извне во время замены. Прежнее содержимое осталось в {aside} и в резервной копии.", ex);
                    }
                    throw new ToolNotExecutedException("Файл с этим именем создан извне во время замены: изменение отменено (Conflict).", ex);
                }
                // The new content owns the name; the old object goes away when our handle closes.
                Ntfs.MarkDelete(Target);
            }
            published = true;
            return written;
        }
        finally
        {
            if (!published)
            {
                try { Ntfs.MarkDelete(temp); }
                catch (IOException) { /* best effort: an orphan .hh-tmp file is harmless and visible */ }
            }
        }
    }

    /// <summary>Deletes the held file through its handle; the name is never looked up again.</summary>
    public void DeleteTarget()
    {
        if (Target is null)
            throw HarnessException.Invalid("Файла уже нет.");
        Ntfs.MarkDelete(Target);
    }

    public void Dispose()
    {
        Target?.Dispose();
        Parent.Dispose();
    }

    private static void Verify(SafeFileHandle target, PathGuard.Resolved path, bool allowReadOnly)
    {
        var attributes = Ntfs.Attributes(target);
        if (attributes.HasFlag(FileAttributes.ReparsePoint))
            throw HarnessException.Denied("Файл является ссылкой (symlink): операция запрещена.");
        if (attributes.HasFlag(FileAttributes.Directory))
            throw HarnessException.Invalid("По этому пути находится каталог, а не файл.");
        if (!allowReadOnly && attributes.HasFlag(FileAttributes.ReadOnly))
            throw HarnessException.Denied("Файл помечен только для чтения: изменение запрещено.");
        PathGuard.VerifyHandle(target, path.Grant.Path, path.FullPath);
        PathGuard.VerifySingleLink(target);
    }
}
