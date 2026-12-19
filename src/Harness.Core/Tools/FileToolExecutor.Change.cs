using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Tools.Files;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools;

[SupportedOSPlatform("windows")]
public sealed partial class FileToolExecutor
{
    /// <summary>Recursive delete is limited to trees a person can actually review in one approval.</summary>
    public const int MaxManifestEntries = 2000;
    public const long MaxManifestBytes = 2L << 30;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathGates = new(StringComparer.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- prepare

    private PreparedToolOperation PrepareWrite(RunContext context, AgentCommand command, Payload p)
    {
        var decision = permissions.ResolvePath(context.Run.Id, command.Operation, p.Str("path", 1000), Need.Write);
        var content = p.OptStr("content", MaxWriteChars) ?? "";
        var expected = p.OptStr("expectedVersion", 200);
        var createOnly = p.OptBool("createOnly", false);
        var append = p.OptBool("append", false);
        p.NoOtherFields();
        var path = decision.Path.FullPath;
        if (Directory.Exists(path))
            throw HarnessException.Invalid("По этому пути находится каталог.");
        var exists = File.Exists(path);
        if (append && createOnly)
            throw HarnessException.Invalid("append и createOnly вместе не используются: append дописывает в конец, а нового файла не требует.");
        if (createOnly && exists)
            throw HarnessException.Conflict("Файл уже существует: createOnly не перезаписывает.");
        if (exists && expected is null)
        {
            var current = CapturedVersion(decision.Path); // the baseline WriteFile binds the decision to the version shown in the approval
            if (command.Operation != Commands.Operations.WriteFile && SeenVersion(context.Run.Id, path) != current)
                throw HarnessException.Invalid("Файл существует, и эту его версию ты в этом запуске не видел: прочитай его (fs_read или fs_stat) " +
                    "и передай expectedVersion, или createOnly для нового файла.");
            expected = current;
        }
        if (!exists && expected is not null && expected != FileVersion.Absent)
            throw HarnessException.Conflict("Файла нет, а expectedVersion указывает на существующую версию: перечитайте каталог.");
        var preview = (exists ? (append ? "Дописывание в конец; перед изменением будет создана резервная копия текущего файла.\n"
            : "Перед заменой будет создана резервная копия текущего файла.\n") : "Новый файл.\n") + WritePreview(decision.Path, content);
        return Prepared(command, decision, Normalized(p, ("path", path), ("expectedVersion", expected ?? FileVersion.Absent), ("createOnly", null),
                ("append", append && exists ? true : null)),
            append && exists ? $"Дописывание в файл {path}" : $"Запись файла {path}", preview);
    }

    private PreparedToolOperation PreparePatch(RunContext context, AgentCommand command, Payload p)
    {
        var decision = permissions.ResolvePath(context.Run.Id, command.Operation, p.Str("path", 1000), Need.Write);
        var patch = p.OptStr("patch", MaxWriteChars);
        var edits = Files.TextEdits.Read(p);
        var expected = p.Str("expectedVersion", 200);
        p.NoOtherFields();
        if ((patch is null) == (edits is null))
            throw HarnessException.Invalid("fs_patch: укажи либо edits (точные замены old -> new), либо patch (unified diff).");
        var path = decision.Path.FullPath;
        if (!File.Exists(path))
            throw HarnessException.Invalid("Файла нет: fs_patch меняет только существующий файл.");
        var (old, version) = ReadWhole(decision.Path);
        if (version != expected)
            throw HarnessException.Conflict("Файл изменился после чтения (версия не совпадает): перечитайте его и пересоберите патч.");
        _ = edits is null ? Patched(old, patch!) : Files.TextEdits.Apply(old ?? "", edits); // a change that does not apply never reaches an approval
        var shown = patch ?? string.Join("\n", edits!.Select(e => $"- {e.Old}\n+ {e.New}"));
        return Prepared(command, decision, Normalized(p, ("path", path)), $"Патч файла {path}",
            "Перед изменением будет создана резервная копия текущего файла.\n" + RuntimeLogTruncate(shown));
    }

    private PreparedToolOperation PrepareMove(RunContext context, AgentCommand command, Payload p)
    {
        var source = permissions.ResolvePath(context.Run.Id, command.Operation, p.Str("source", 1000), Need.Write);
        var destination = permissions.ResolvePath(context.Run.Id, command.Operation, p.Str("destination", 1000), Need.Write);
        var expected = p.OptStr("expectedVersion", 200);
        p.NoOtherFields();
        if (Directory.Exists(source.Path.FullPath))
            throw HarnessException.Invalid("Перенос каталогов в этой версии не поддерживается: переносите файлы по одному.");
        if (!File.Exists(source.Path.FullPath))
            throw HarnessException.Invalid("Исходного файла нет.");
        if (File.Exists(destination.Path.FullPath) || Directory.Exists(destination.Path.FullPath))
            throw HarnessException.Conflict("Назначение уже существует: перенос не перезаписывает.");
        var access = new List<Access> { source.Access, destination.Access };
        if (!string.Equals(Path.GetDirectoryName(source.Path.FullPath), Path.GetDirectoryName(destination.Path.FullPath), StringComparison.OrdinalIgnoreCase))
            access.Add(permissions.ResolvePath(context.Run.Id, command.Operation, source.Path.FullPath, Need.Delete).Access); // the file leaves its folder
        var combined = PermissionEvaluator.Combine([.. access]);
        var payload = Normalized(p, ("source", source.Path.FullPath), ("destination", destination.Path.FullPath));
        return new PreparedToolOperation(command with { Payload = payload }, source.PolicyVersion, combined == Access.Ask,
            JsonSerializer.Serialize(Safe(payload), CommandJson.Options), $"Перенос {source.Path.FullPath} -> {destination.Path.FullPath}",
            "Перед переносом будет создана резервная копия файла.") { Target = source.Path.FullPath };
    }

    private PreparedToolOperation PrepareDelete(RunContext context, AgentCommand command, Payload p)
    {
        var decision = permissions.ResolvePath(context.Run.Id, command.Operation, p.Str("path", 1000), Need.Delete);
        var recursive = p.OptBool("recursive", false);
        var expected = p.OptStr("expectedVersion", 200);
        p.NoOtherFields();
        var path = decision.Path.FullPath;
        if (File.Exists(path))
        {
            if (expected is null)
                throw HarnessException.Invalid("Для удаления файла нужен expectedVersion из fs_stat или fs_read.");
            return Prepared(command, decision, Normalized(p, ("path", path), ("recursive", null)), $"Удаление файла {path}",
                $"Удаление файла {path} ({new FileInfo(path).Length} байт). Перед удалением будет создана резервная копия.");
        }
        if (!Directory.Exists(path))
            throw HarnessException.Invalid("Нет такого файла или каталога.");
        if (PathGuard.IsInside(path, PathGuard.Normalize(decision.Path.Grant.Path)))
            throw HarnessException.Denied("Разрешённый каталог целиком не удаляется.");
        if (!recursive)
        {
            if (Directory.EnumerateFileSystemEntries(path).Any())
                throw HarnessException.Invalid("Каталог не пуст: для удаления дерева нужен recursive=true и подтверждение пользователя.");
            return Prepared(command, decision, Normalized(p, ("path", path)), $"Удаление пустого каталога {path}");
        }
        var manifest = Manifest(path, decision.Policy);
        // Mass deletion always needs the user's decision, whatever the folder rule says (spec 13 section 12).
        return Prepared(command, decision, Normalized(p, ("path", path), ("manifest", manifest.Hash)), $"Удаление дерева {path}",
            manifest.Preview(path), forceApproval: true);
    }

    // ---------------------------------------------------------------- execute

    private async Task<ToolExecutionResult> WriteAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var decision = Resolve(context, command, p.Str("path", 1000), Need.Write);
        var content = p.OptStr("content", MaxWriteChars) ?? "";
        var expected = p.Str("expectedVersion", 200);
        var append = p.OptBool("append", false);
        p.NoOtherFields();
        if (!append)
            return await ReplaceAsync(context, decision, expected, "write", (old, head) => Encode(content, head), ct);
        // Appending keeps the file's encoding: the old text is decoded once and written back with the new part.
        return await ReplaceAsync(context, decision, expected, "write", (old, head) =>
        {
            var encoding = TextDecoding.Detect(head);
            var text = TextDecoding.Decode(old.AsSpan(TextDecoding.BomLength(encoding, head)), encoding, atEnd: true).Text;
            return Encode(text + content, head);
        }, ct, needOld: true);
    }

    private async Task<ToolExecutionResult> PatchAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var decision = Resolve(context, command, p.Str("path", 1000), Need.Write);
        var patch = p.OptStr("patch", MaxWriteChars);
        var edits = Files.TextEdits.Read(p);
        var expected = p.Str("expectedVersion", 200);
        p.NoOtherFields();
        return await ReplaceAsync(context, decision, expected, "patch", (old, head) =>
        {
            var encoding = TextDecoding.Detect(head);
            var text = TextDecoding.Decode(old.AsSpan(TextDecoding.BomLength(encoding, head)), encoding, atEnd: true).Text;
            return Encode(edits is null ? UnifiedPatch.Apply(text, patch!).Text : Files.TextEdits.Apply(text, edits), head);
        }, ct, needOld: true);
    }

    /// <summary>
    /// Shared replace sequence: lock, open, backup with version check (one pass), durable plan, publication.
    /// Everything before publication is "not executed"; the publication itself decides the rest.
    /// </summary>
    private async Task<ToolExecutionResult> ReplaceAsync(ToolExecutionContext context, PathDecision decision, string expected, string kind,
        Func<byte[], byte[], byte[]> produce, CancellationToken ct, bool needOld = false)
    {
        var path = decision.Path.FullPath;
        await using var gate = await LockAsync([path], ct);
        FileBackup? backup = null;
        byte[] content;
        string before;
        FileChange change;
        try
        {
            BeforeSideEffect?.Invoke(path);
            change = await OpenChangeAsync(decision.Path, ct);
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            throw NotExecuted(ex);
        }
        using (change)
        {
            try
            {
                byte[] old = [], head = [];
                if (change.Exists)
                {
                    if (backups is null)
                        throw HarnessException.Denied("Хранилище резервных копий не подключено: изменение существующих файлов запрещено.");
                    var reserved = backups.Reserve(context.InvocationId, path, change.Size, change.Size);
                    (backup, before) = await backups.CopyAsync(reserved, change, ct);
                    if (before != expected)
                        throw HarnessException.Conflict("Файл изменён после чтения (пользователем или другим сотрудником): запись отменена, перечитайте файл.");
                    old = needOld ? await change.ReadAllAsync(MaxWholeFileBytes, ct) : [];
                    head = needOld ? old[..Math.Min(4096, old.Length)] : await ReadHeadAsync(change, ct);
                }
                else
                {
                    before = FileVersion.Absent;
                    if (expected != FileVersion.Absent)
                        throw HarnessException.Conflict("Файл удалён после чтения: запись отменена.");
                }
                content = produce(old, head);
                context.RecordEffect(JsonSerializer.Serialize(new { kind, path, before, after = FileVersion.Of(content), backupId = backup?.Id }));
            }
            catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                if (backup is not null)
                    backups!.Release(backup);
                throw NotExecuted(ex);
            }
            try
            {
                await change.PublishAsync(content, ct, Hooks);
            }
            catch (ToolNotExecutedException)
            {
                if (backup is not null)
                    backups!.Release(backup);
                throw;
            }
        }
        AfterSideEffect?.Invoke(path);
        var after = FileVersion.Of(content);
        return new(new { path, created = before == FileVersion.Absent, bytes = content.Length, beforeVersion = before, afterVersion = after, backupId = backup?.Id },
            $"Записано байт: {content.Length}") { BeforeVersion = before, AfterVersion = after, BackupId = backup?.Id };
    }

    private ToolExecutionResult Mkdir(ToolExecutionContext context, AgentCommand command, Payload p)
    {
        PathDecision decision;
        try
        {
            decision = Resolve(context, command, p.Str("path", 1000), Need.Write);
            p.NoOtherFields();
        }
        catch (HarnessException ex)
        {
            throw NotExecuted(ex);
        }
        var path = decision.Path.FullPath;
        if (File.Exists(path))
            throw new ToolNotExecutedException("По этому пути находится файл.", code: "Conflict");
        var existed = Directory.Exists(path);
        if (!existed)
        {
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "mkdir", path }));
            BeforeSideEffect?.Invoke(path);
            try
            {
                Directory.CreateDirectory(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !Directory.Exists(path))
            {
                throw NotExecuted(ex);
            }
        }
        using var handle = Ntfs.Open(path, Ntfs.ListDirectory | Ntfs.ReadAttributes | Ntfs.Delete, Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
        try
        {
            PathGuard.VerifyHandle(handle, decision.Path.Grant.Path, path);
        }
        catch (HarnessException)
        {
            if (!existed)
                Ntfs.MarkDelete(handle); // created through a swapped link: undo and refuse
            throw;
        }
        AfterSideEffect?.Invoke(path);
        return new(new { path, created = !existed }, existed ? "Каталог уже был" : "Каталог создан");
    }

    private async Task<ToolExecutionResult> MoveAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        PathDecision source, destination;
        string? expected;
        try
        {
            source = Resolve(context, command, p.Str("source", 1000), Need.Write);
            destination = Resolve(context, command, p.Str("destination", 1000), Need.Write);
            expected = p.OptStr("expectedVersion", 200);
            p.NoOtherFields();
            if (!string.Equals(Path.GetDirectoryName(source.Path.FullPath), Path.GetDirectoryName(destination.Path.FullPath), StringComparison.OrdinalIgnoreCase))
                Resolve(context, command, source.Path.FullPath, Need.Delete);
        }
        catch (HarnessException ex)
        {
            throw NotExecuted(ex);
        }
        var from = source.Path.FullPath;
        var to = destination.Path.FullPath;
        await using var gate = await LockAsync([from, to], ct);
        FileBackup? backup = null;
        FileChange? change = null;
        SafeFileHandle? targetParent = null;
        try
        {
            BeforeSideEffect?.Invoke(from);
            change = await OpenChangeAsync(source.Path, ct);
            if (!change.Exists)
                throw HarnessException.Conflict("Исходного файла уже нет.");
            if (backups is null)
                throw HarnessException.Denied("Хранилище резервных копий не подключено: перенос запрещён.");
            string version;
            (backup, version) = await backups.CopyAsync(backups.Reserve(context.InvocationId, from, change.Size, 0), change, ct);
            if (expected is not null && version != expected)
                throw HarnessException.Conflict("Файл изменён после чтения: перенос отменён.");
            var parentPath = Path.GetDirectoryName(to) ?? throw HarnessException.Invalid("У назначения нет каталога.");
            targetParent = Ntfs.Open(parentPath, Ntfs.AddFile | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
            PathGuard.VerifyHandle(targetParent, destination.Path.Grant.Path, parentPath);
            if (Ntfs.Identity(targetParent).Volume != Ntfs.Identity(change.Target!).Volume)
                throw HarnessException.Invalid("Перенос между томами не поддерживается: он не атомарен.");
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "move", source = from, destination = to, before = version, backupId = backup.Id }));
            ct.ThrowIfCancellationRequested();
            try
            {
                Ntfs.Rename(change.Target!, targetParent, Path.GetFileName(to), replaceIfExists: false);
            }
            catch (IOException ex)
            {
                throw new ToolNotExecutedException("Назначение занято или недоступно: перенос не выполнен.", ex, "Conflict");
            }
            AfterSideEffect?.Invoke(to);
            return new(new { source = from, destination = to, version, backupId = backup.Id }, "Файл перенесён")
                { BeforeVersion = version, AfterVersion = version, BackupId = backup.Id };
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (backup is not null)
                backups!.Release(backup);
            throw NotExecuted(ex);
        }
        catch (ToolNotExecutedException)
        {
            if (backup is not null)
                backups!.Release(backup);
            throw;
        }
        finally
        {
            targetParent?.Dispose();
            change?.Dispose();
        }
    }

    private async Task<ToolExecutionResult> DeleteAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        PathDecision decision;
        string? expected, manifest;
        try
        {
            decision = Resolve(context, command, p.Str("path", 1000), Need.Delete);
            p.OptBool("recursive", false);
            expected = p.OptStr("expectedVersion", 200);
            manifest = p.OptStr("manifest", 200);
            p.NoOtherFields();
        }
        catch (HarnessException ex)
        {
            throw NotExecuted(ex);
        }
        var path = decision.Path.FullPath;
        if (manifest is not null)
            return await DeleteTreeAsync(context, decision, manifest, ct);
        await using var gate = await LockAsync([path], ct);
        if (expected is null)
            return DeleteEmptyDirectory(context, decision);
        FileBackup? backup = null;
        try
        {
            BeforeSideEffect?.Invoke(path);
            using var change = await OpenChangeAsync(decision.Path, ct);
            if (!change.Exists)
                throw HarnessException.Conflict("Файла уже нет.");
            if (backups is null)
                throw HarnessException.Denied("Хранилище резервных копий не подключено: удаление запрещено.");
            string version;
            (backup, version) = await backups.CopyAsync(backups.Reserve(context.InvocationId, path, change.Size, 0), change, ct);
            if (version != expected)
                throw HarnessException.Conflict("Файл изменён после чтения: удаление отменено.");
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "delete", path, before = version, after = FileVersion.Absent, backupId = backup.Id }));
            ct.ThrowIfCancellationRequested();
            change.DeleteTarget();
            AfterSideEffect?.Invoke(path);
            return new(new { path, deleted = new[] { path }, backupId = backup.Id, beforeVersion = version }, "Файл удалён")
                { BeforeVersion = version, AfterVersion = FileVersion.Absent, BackupId = backup.Id };
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            if (backup is not null)
                backups!.Release(backup);
            throw NotExecuted(ex);
        }
    }

    private ToolExecutionResult DeleteEmptyDirectory(ToolExecutionContext context, PathDecision decision)
    {
        var path = decision.Path.FullPath;
        try
        {
            using var handle = Ntfs.Open(path, Ntfs.ListDirectory | Ntfs.ReadAttributes | Ntfs.Delete, Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
            PathGuard.VerifyHandle(handle, decision.Path.Grant.Path, path);
            if (Ntfs.Attributes(handle).HasFlag(FileAttributes.ReparsePoint))
                throw HarnessException.Denied("Каталог является ссылкой.");
            if (SafeDirectoryListing.ReadHandle(handle, 1).Entries.Count > 0)
                throw HarnessException.Invalid("Каталог не пуст.");
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "rmdir", path }));
            BeforeSideEffect?.Invoke(path);
            Ntfs.MarkDelete(handle);
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException)
        {
            throw NotExecuted(ex);
        }
        AfterSideEffect?.Invoke(path);
        return new(new { path, deleted = new[] { path } }, "Каталог удалён") { BeforeVersion = "dir", AfterVersion = FileVersion.Absent };
    }

    /// <summary>
    /// Deletes exactly the approved manifest. A different tree voids the approval before anything is touched;
    /// every file is backed up and checked against its manifest version; the result lists what was removed.
    /// </summary>
    private async Task<ToolExecutionResult> DeleteTreeAsync(ToolExecutionContext context, PathDecision decision, string approved, CancellationToken ct)
    {
        var root = decision.Path.FullPath;
        TreeManifest manifest;
        try
        {
            manifest = Manifest(root, decision.Policy);
            if (manifest.Hash != approved)
                throw HarnessException.Conflict("Дерево изменилось после подтверждения: удаление отменено, нужен новый запрос.");
            if (backups is null)
                throw HarnessException.Denied("Хранилище резервных копий не подключено: удаление запрещено.");
            backups.EnsureQuota(context.InvocationId, manifest.TotalBytes);
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "delete-tree", path = root, manifest = approved, entries = manifest.Entries.Count }));
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException)
        {
            throw NotExecuted(ex);
        }
        var deleted = new List<string>();
        var backupIds = new List<Guid>();
        string? failure = null;
        foreach (var entry in manifest.Entries.Where(e => !e.Directory).Concat(manifest.Entries.Where(e => e.Directory).OrderByDescending(e => e.Relative.Length)))
        {
            var full = Path.Combine(root, entry.Relative);
            try
            {
                ct.ThrowIfCancellationRequested();
                var rule = PathGuard.RuleFor(full, decision.Policy.Folders)!;
                var resolved = new PathGuard.Resolved(full, rule, rule.Delete);
                if (entry.Directory)
                {
                    using var dir = Ntfs.Open(full, Ntfs.ListDirectory | Ntfs.ReadAttributes | Ntfs.Delete, Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
                    PathGuard.VerifyHandle(dir, rule.Path, full);
                    Ntfs.MarkDelete(dir);
                }
                else
                {
                    using var change = await OpenChangeAsync(resolved, ct);
                    var (backup, version) = await backups!.CopyAsync(backups.Reserve(context.InvocationId, full, change.Size, 0), change, ct);
                    backupIds.Add(backup.Id);
                    if (version != entry.Version)
                        throw HarnessException.Conflict($"Файл {entry.Relative} изменился после подтверждения.");
                    change.DeleteTarget();
                }
                deleted.Add(entry.Relative);
            }
            catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                failure = $"{entry.Relative}: {ex.Message}";
                break;
            }
        }
        try
        {
            if (failure is null)
            {
                using var top = Ntfs.Open(root, Ntfs.ListDirectory | Ntfs.ReadAttributes | Ntfs.Delete, Ntfs.ShareRead | Ntfs.ShareWrite, directory: true);
                PathGuard.VerifyHandle(top, decision.Path.Grant.Path, root);
                Ntfs.MarkDelete(top);
                deleted.Add(".");
            }
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException)
        {
            failure = $".: {ex.Message}";
        }
        AfterSideEffect?.Invoke(root);
        // Partial results are known per object, so they are reported, not hidden as unknown.
        return new(new { path = root, deleted, partial = failure is not null, failure, backupIds },
            failure is null ? $"Удалено объектов: {deleted.Count}" : $"Удалено частично ({deleted.Count} из {manifest.Entries.Count + 1}): {failure}")
            { BeforeVersion = "manifest:" + approved, AfterVersion = failure is null ? FileVersion.Absent : null };
    }

    // ---------------------------------------------------------------- helpers

    private sealed record ManifestEntry(string Relative, bool Directory, long Size, string Version);

    private sealed record TreeManifest(IReadOnlyList<ManifestEntry> Entries, string Hash, long TotalBytes)
    {
        public string Preview(string root)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Удаление дерева {root}: объектов {Entries.Count}, файлов {Entries.Count(e => !e.Directory)}, {TotalBytes} байт.");
            sb.AppendLine("Перед удалением каждый файл будет сохранён в резервную копию. Если дерево изменится, удаление отменится.");
            foreach (var e in Entries.Take(100))
                sb.AppendLine((e.Directory ? "  [каталог] " : "  ") + e.Relative + (e.Directory ? "" : $" ({e.Size} байт)"));
            if (Entries.Count > 100)
                sb.AppendLine($"  ... и ещё {Entries.Count - 100}");
            return sb.ToString();
        }
    }

    /// <summary>Exact list of objects, sizes and versions under a folder; links, protected data or a Delete=Deny part refuse it.</summary>
    private TreeManifest Manifest(string root, PermissionPolicy policy)
    {
        var entries = new List<ManifestEntry>();
        var stack = new Stack<string>();
        stack.Push(root);
        long total = 0;
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            using var handle = Ntfs.Open(dir, Ntfs.ListDirectory | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete, directory: true);
            var rule = PathGuard.RuleFor(dir, policy.Folders) ?? throw HarnessException.Denied("Часть дерева вне разрешённых каталогов.");
            PathGuard.VerifyHandle(handle, rule.Path, dir);
            foreach (var e in SafeDirectoryListing.ReadHandle(handle, MaxManifestEntries + 1).Entries.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase))
            {
                var full = Path.Combine(dir, e.Name);
                if (e.Link)
                    throw HarnessException.Denied($"В дереве есть ссылка ({Path.GetRelativePath(root, full)}): массовое удаление запрещено.");
                if (permissions.IsProtected(full) || PathGuard.RuleFor(full, policy.Folders) is not { Delete: not Access.Deny })
                    throw HarnessException.Denied($"Часть дерева нельзя удалять: {Path.GetRelativePath(root, full)}.");
                if (full.Split(Path.DirectorySeparatorChar).Any(s => s.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                    throw new HarnessException("ProtectedPath", "В дереве есть каталог .git: он удаляется только вручную.");
                var relative = Path.GetRelativePath(root, full);
                if (e.Dir)
                {
                    entries.Add(new ManifestEntry(relative, true, 0, "dir"));
                    stack.Push(full);
                }
                else
                {
                    total += e.Size ?? 0;
                    using var file = Ntfs.Open(full, Ntfs.GenericRead | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete);
                    PathGuard.VerifyHandle(file, rule.Path, full);
                    entries.Add(new ManifestEntry(relative, false, e.Size ?? 0, Ntfs.VersionAsync(file, CancellationToken.None).GetAwaiter().GetResult()));
                }
                if (entries.Count > MaxManifestEntries || total > MaxManifestBytes)
                    throw HarnessException.Invalid($"Дерево больше {MaxManifestEntries} объектов или {MaxManifestBytes >> 30} ГБ: удаляйте частями.");
            }
        }
        entries.Sort((a, b) => string.Compare(a.Relative, b.Relative, StringComparison.OrdinalIgnoreCase));
        var canonical = string.Join("\n", entries.Select(e => $"{(e.Directory ? "d" : "f")}|{e.Relative}|{e.Size}|{e.Version}"));
        return new TreeManifest(entries, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))), total);
    }

    /// <summary>Opens the target for a change; a short sharing conflict (an IDE saving) is retried briefly, then refused.</summary>
    private async Task<FileChange> OpenChangeAsync(PathGuard.Resolved path, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return FileChange.Open(path, Hooks);
            }
            catch (HarnessException ex) when (ex.Code == "Busy" && attempt < 4)
            {
                await Task.Delay(200, ct);
            }
        }
    }

    /// <summary>In-process serialization of changes to the same paths; external writers meet the sharing lock instead.</summary>
    private static async Task<IAsyncDisposable> LockAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var taken = new List<SemaphoreSlim>();
        foreach (var path in paths.Select(PathGuard.Normalize).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var gate = PathGates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
            if (!await gate.WaitAsync(TimeSpan.FromSeconds(30), ct))
            {
                foreach (var t in taken)
                    t.Release();
                throw new ToolNotExecutedException("Файл долго изменяется другим вызовом: повторите позже.", code: "Busy");
            }
            taken.Add(gate);
        }
        return new Release(taken);
    }

    private sealed class Release(List<SemaphoreSlim> gates) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            foreach (var g in gates)
                g.Release();
            return ValueTask.CompletedTask;
        }
    }

    private static ToolNotExecutedException NotExecuted(Exception ex) => ex as ToolNotExecutedException
        ?? new ToolNotExecutedException(ex.Message, ex, ex switch
        {
            HarnessException h => h.Code,
            OperationCanceledException => "Cancelled",
            _ when Ntfs.IsSharingViolation(ex) => "Busy",
            _ => "ToolFailure",
        });

    private static async Task<byte[]> ReadHeadAsync(FileChange change, CancellationToken ct)
    {
        var head = new byte[(int)Math.Min(4096, change.Size)];
        var read = head.Length == 0 ? 0 : await RandomAccess.ReadAsync(change.Target!, head, 0, ct);
        return head[..read];
    }

    /// <summary>New text keeps the encoding (and BOM) of the file it replaces; new files are UTF-8 without BOM.</summary>
    private static byte[] Encode(string text, ReadOnlySpan<byte> oldHead)
    {
        var encoding = oldHead.Length == 0 ? "utf-8" : TextDecoding.Detect(oldHead);
        if (encoding == "binary")
            encoding = "utf-8";
        var codec = TextDecoding.ForWrite(encoding);
        var bom = TextDecoding.BomLength(encoding, oldHead) > 0 ? codec.GetPreamble() : [];
        if (encoding == "utf-8" && TextDecoding.BomLength("utf-8", oldHead) > 0)
            bom = [0xEF, 0xBB, 0xBF];
        var body = encoding == "windows-1251" ? Strict1251(text) : codec.GetBytes(text);
        return [.. bom, .. body];
    }

    private static byte[] Strict1251(string text)
    {
        var codec = Encoding.GetEncoding(1251, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        try
        {
            return codec.GetBytes(text);
        }
        catch (EncoderFallbackException)
        {
            throw HarnessException.Invalid("Текст содержит символы, которых нет в кодировке файла windows-1251.");
        }
    }

    private static string Patched(string? old, string patch) => UnifiedPatch.Apply(old ?? "", patch).Text;

    /// <summary>Current version of a file outside any lock, for binding a baseline WriteFile approval.</summary>
    private static string CapturedVersion(PathGuard.Resolved path)
    {
        using var handle = OpenVerified(path);
        return Ntfs.VersionAsync(handle, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>Read handle on the exact requested object: real path inside the grant, not a link, one name only.</summary>
    private static SafeFileHandle OpenVerified(PathGuard.Resolved path)
    {
        var handle = Ntfs.TryOpen(path.FullPath, Ntfs.GenericRead | Ntfs.ReadAttributes, Ntfs.ShareRead | Ntfs.ShareWrite | Ntfs.ShareDelete,
            false, out var error);
        if (handle is null)
            throw error is Ntfs.ErrorSharingViolation or Ntfs.ErrorLockViolation
                ? HarnessException.Busy("Файл открыт другим процессом: его текущую версию нельзя прочитать. Повторите позже.")
                : HarnessException.Invalid($"Файл недоступен (Win32 {error}).");
        try
        {
            PathGuard.VerifyHandle(handle, path.Grant.Path, path.FullPath);
            if (Ntfs.Attributes(handle).HasFlag(FileAttributes.ReparsePoint))
                throw HarnessException.Denied("Файл является ссылкой: операция запрещена.");
            PathGuard.VerifySingleLink(handle);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    /// <summary>Whole text and version of a file (bounded), for patch validation before an approval.</summary>
    private static (string Text, string Version) ReadWhole(PathGuard.Resolved path)
    {
        using var handle = OpenVerified(path);
        var size = Ntfs.Standard(handle).Size;
        if (size > MaxWholeFileBytes)
            throw HarnessException.Invalid($"Файл больше {MaxWholeFileBytes >> 20} МБ: fs_patch не поддерживается, используйте fs_write.");
        var bytes = new byte[size];
        var read = RandomAccess.Read(handle, bytes, 0);
        var version = FileVersion.Of(bytes.AsSpan(0, read));
        var encoding = TextDecoding.Detect(bytes.AsSpan(0, Math.Min(read, 4096)));
        return (TextDecoding.Decode(bytes.AsSpan(TextDecoding.BomLength(encoding, bytes), read - TextDecoding.BomLength(encoding, bytes)), encoding, true).Text, version);
    }

    private string WritePreview(PathGuard.Resolved resolved, string content)
    {
        if (!File.Exists(resolved.FullPath))
            return log.Masker.Apply(LineDiff.Unified(null, content));
        // A write grant is not a read grant: never expose old contents through an approval preview.
        if (resolved.Grant.Read == Access.Deny)
            return log.Masker.Apply("Замена существующего файла. Чтение сотруднику не разрешено, прежнее содержимое не показано.\n" + LineDiff.Unified(null, content));
        try
        {
            var (old, _) = ReadWhole(resolved);
            if (old.Contains('\0'))
                throw HarnessException.Invalid("двоичный файл");
            return log.Masker.Apply(LineDiff.Unified(old, content));
        }
        catch (Exception ex) when (ex is HarnessException or IOException or UnauthorizedAccessException)
        {
            return log.Masker.Apply($"Замена файла. Его прежнее содержимое не показано: {ex.Message}\n" + LineDiff.Unified(null, content));
        }
    }

    private static string RuntimeLogTruncate(string text) => Runtime.RuntimeLog.Truncate(text, 20_000);
}
