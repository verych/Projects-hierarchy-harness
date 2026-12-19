using System.Runtime.Versioning;
using System.Security.Cryptography;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools.Files;

/// <summary>Result of a restore check: what is on disk now compared with the state the operation left.</summary>
public sealed record RestorePreview(FileBackup Backup, string CurrentVersion, string? ExpectedVersion, bool ChangedSince);

/// <summary>
/// Point backups (plan 19): only the affected file, in the protected data folder, within a per-run quota
/// (policy) and a total quota, reserved in one SQLite transaction before copying. A hardlink is never a
/// copy; the copy is re-hashed before it counts. No space or quota means the destructive operation is
/// refused. Retention cleanup never touches copies of running or OutcomeUnknown operations.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileBackupStore(IHarnessStore store, RuntimeLog log, string directory)
{
    public const string TotalQuotaKey = "backups.totalBytes";
    public const string RetentionDaysKey = "backups.retentionDays";
    public const long DefaultTotalQuota = 20L << 30;
    public const int DefaultRetentionDays = 14;
    /// <summary>Space kept free besides the copy and the new content, so the database itself can still be written.</summary>
    public const long FreeSpaceMargin = 256L << 20;

    public string Directory => directory;

    /// <summary>Test hook: free bytes on the backup volume.</summary>
    internal Func<string, long> FreeSpace { get; set; } = path => new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;

    /// <summary>Checks space and both quotas for a total amount without reserving (manifest delete checks the whole tree first).</summary>
    public void EnsureQuota(Guid? invocationId, long bytes)
    {
        System.IO.Directory.CreateDirectory(directory);
        if (FreeSpace(directory) < bytes + FreeSpaceMargin)
            throw new HarnessException("DiskFull", "Нет места под обязательные резервные копии: операция не выполнена.");
        store.Read(s => CheckQuota(s, invocationId is { } id ? s.Tools.GetInvocation(id) : null, bytes));
    }

    /// <summary>Reserves quota for a copy of <paramref name="bytes"/> bytes; throws QuotaExceeded or DiskFull, which mean "not executed".</summary>
    public FileBackup Reserve(Guid? invocationId, string originalPath, long bytes, long newContentBytes)
    {
        System.IO.Directory.CreateDirectory(directory);
        if (FreeSpace(directory) < bytes + newContentBytes + FreeSpaceMargin)
            throw new HarnessException("DiskFull", "Нет места под обязательную резервную копию: операция не выполнена.");
        return store.Write(s =>
        {
            var invocation = invocationId is { } id ? s.Tools.GetInvocation(id) : null;
            CheckQuota(s, invocation, bytes);
            var days = int.TryParse(s.Settings.Get(RetentionDaysKey), out var d) && d > 0 ? d : DefaultRetentionDays;
            var backup = new FileBackup
            {
                Id = Guid.NewGuid(), ToolInvocationId = invocationId, RunId = invocation?.RunId, AgentId = invocation?.AgentId,
                OriginalPath = originalPath, Bytes = bytes, State = "Reserved", CreatedAt = s.Now, RetainUntil = s.Now.AddDays(days),
                StoragePath = Path.Combine(directory, s.Now.ToString("yyyyMM"), $"{Guid.NewGuid():N}.bin"),
            };
            s.Tools.InsertBackup(backup);
            return backup;
        });
    }

    /// <summary>
    /// Copies the held file while hashing it; the returned version is the file's current version, so the
    /// caller compares expectedVersion against the same bytes that were saved. The copy is re-read and checked.
    /// </summary>
    internal async Task<(FileBackup Backup, string Version)> CopyAsync(FileBackup reserved, FileChange source, CancellationToken ct)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(reserved.StoragePath)!);
            string version;
            await using (var copy = new FileStream(reserved.StoragePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                version = await source.VersionAsync(ct, chunk => copy.Write(chunk.Span));
                copy.Flush(flushToDisk: true);
            }
            if (await HashFileAsync(reserved.StoragePath, ct) != version)
                throw new IOException("Резервная копия не совпала с исходным файлом.");
            var active = store.Write(s =>
            {
                var b = s.Tools.GetBackup(reserved.Id)!;
                b.State = "Active";
                b.VerifiedAt = s.Now;
                var saved = new FileBackup
                {
                    Id = b.Id, ToolInvocationId = b.ToolInvocationId, RunId = b.RunId, AgentId = b.AgentId, OriginalPath = b.OriginalPath,
                    Identity = source.Identity?.ToString(), Version = version, Bytes = b.Bytes, StoragePath = b.StoragePath, State = "Active",
                    CreatedAt = b.CreatedAt, VerifiedAt = s.Now, RetainUntil = b.RetainUntil,
                };
                s.Tools.UpdateBackup(saved);
                if (saved.RunId is { } runId && s.Runs.Get(runId) is { } run)
                    log.Emit(s, EventScope.Of(run), EventTypes.FileBackupCreated, $"Резервная копия: {Path.GetFileName(saved.OriginalPath)}",
                        detail: EventDetail.Detailed, details: new { backupId = saved.Id, saved.OriginalPath, saved.Bytes });
                return saved;
            });
            return (active, version);
        }
        catch
        {
            Abandon(reserved, "копия не создана");
            throw;
        }
    }

    private static int CheckQuota(IDataSession s, ToolInvocation? invocation, long bytes)
    {
        if (invocation is not null)
        {
            var perRun = s.Settings.GetPolicy(invocation.AgentId).MaxBackupBytesPerRun;
            if (s.Tools.BackupBytes(invocation.RunId) + bytes > perRun)
                throw new HarnessException("QuotaExceeded", $"Квота резервных копий запуска ({perRun / (1024 * 1024)} МБ) исчерпана: операция не выполнена.");
        }
        var total = long.TryParse(s.Settings.Get(TotalQuotaKey), out var q) && q > 0 ? q : DefaultTotalQuota;
        if (s.Tools.BackupBytes(null) + bytes > total)
            throw new HarnessException("QuotaExceeded", "Общая квота резервных копий исчерпана: операция не выполнена.");
        return 0;
    }

    public void Abandon(FileBackup reserved, string why)
    {
        TryDelete(reserved.StoragePath);
        try
        {
            store.Write(s =>
            {
                if (s.Tools.GetBackup(reserved.Id) is { State: "Reserved" or "Active" } b)
                {
                    b.State = "Failed";
                    b.Note = why;
                    s.Tools.UpdateBackup(b);
                }
                return 0;
            });
        }
        catch (StorageWriteException)
        {
            // A Reserved row without a file is harmless; cleanup marks it later.
        }
    }

    /// <summary>Copy that was taken but is no longer needed because the operation did not change anything.</summary>
    public void Release(FileBackup backup) => Abandon(backup, "операция не выполнена, копия не нужна");

    public RestorePreview Preview(Guid backupId)
    {
        var (backup, expected) = store.Read(s =>
        {
            var b = s.Tools.GetBackup(backupId) ?? throw HarnessException.NotFound("Резервная копия");
            var invocation = b.ToolInvocationId is { } id ? s.Tools.GetInvocation(id) : null;
            return (b, invocation?.AfterVersion);
        });
        var current = CurrentVersion(backup.OriginalPath);
        return new RestorePreview(backup, current, expected, expected is not null && current != expected);
    }

    /// <summary>
    /// Restores this exact version. If the file changed after the operation, a second explicit confirmation
    /// is required, and the current content is backed up first, so the restore itself can be undone.
    /// </summary>
    public async Task<RestorePreview> RestoreAsync(Guid backupId, bool overwriteChanges, CancellationToken ct)
    {
        var preview = Preview(backupId);
        if (preview.Backup.State is not ("Active" or "Restored"))
            throw HarnessException.Invalid("Эта копия недоступна для восстановления (" + preview.Backup.State + ").");
        if (preview.ChangedSince && !overwriteChanges)
            throw HarnessException.Conflict("Файл изменился после операции. Подтвердите перезапись новых изменений отдельно.");
        if (await HashFileAsync(preview.Backup.StoragePath, ct) != preview.Backup.Version)
            throw HarnessException.Invalid("Резервная копия повреждена: восстановление отменено.");
        var parent = Path.GetDirectoryName(preview.Backup.OriginalPath)!;
        var resolved = new PathGuard.Resolved(preview.Backup.OriginalPath, new FolderRule(parent, Access.Allow, Access.Allow, Access.Deny), Access.Allow);
        using var change = FileChange.Open(resolved, allowReadOnly: false);
        var now = await change.VersionAsync(ct);
        if (now != preview.CurrentVersion)
            throw HarnessException.Conflict("Файл изменился во время восстановления: повторите проверку.");
        if (change.Exists)
        {
            var safety = Reserve(null, preview.Backup.OriginalPath, change.Size, preview.Backup.Bytes);
            await CopyAsync(safety, change, ct);
        }
        await change.PublishAsync(async (temp, token) =>
        {
            await using var source = new FileStream(preview.Backup.StoragePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            var buffer = new byte[1 << 20];
            long offset = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, token)) > 0)
            {
                await RandomAccess.WriteAsync(temp, buffer.AsMemory(0, read), offset, token);
                offset += read;
            }
            return offset;
        }, ct);
        store.Write(s =>
        {
            var b = s.Tools.GetBackup(backupId)!;
            b.State = "Restored";
            b.RestoredAt = s.Now;
            s.Tools.UpdateBackup(b);
            var run = b.RunId is { } runId ? s.Runs.Get(runId) : null;
            return log.Emit(s, run is null ? new EventScope() : EventScope.Of(run), EventTypes.ToolRestored,
                $"Восстановлен файл {Path.GetFileName(b.OriginalPath)} из резервной копии", byUser: true,
                details: new { backupId, b.OriginalPath, overwriteChanges });
        });
        return Preview(backupId);
    }

    /// <summary>Retention cleanup. Copies of operations still running, waiting or with an unknown outcome stay.</summary>
    public int Cleanup()
    {
        var due = store.Read(s => s.Tools.ListBackupsDue(s.Now, 200)
            .Where(b => b.ToolInvocationId is not { } id || s.Tools.GetInvocation(id)?.State is not
                (ToolInvocationState.Running or ToolInvocationState.OutcomeUnknown or ToolInvocationState.WaitingApproval or ToolInvocationState.Pending))
            .ToList());
        foreach (var b in due)
        {
            TryDelete(b.StoragePath);
            store.Write(s =>
            {
                if (s.Tools.GetBackup(b.Id) is { } current && current.State != "Purged")
                {
                    current.State = "Purged";
                    s.Tools.UpdateBackup(current);
                }
                return 0;
            });
        }
        return due.Count;
    }

    public static string CurrentVersion(string path)
    {
        if (!File.Exists(path))
            return FileVersion.Absent;
        using var handle = Ntfs.Open(path, Ntfs.GenericRead | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete);
        return Ntfs.VersionAsync(handle, CancellationToken.None).GetAwaiter().GetResult();
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return FileVersion.Of(hash, stream.Length);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Retried by the next cleanup.
        }
    }
}
