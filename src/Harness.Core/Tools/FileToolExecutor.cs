using System.Runtime.Versioning;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tools.Files;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools;

/// <summary>
/// File tools v1 over the original project, in place (spec 13 sections 7-12): stat, list, read, search
/// read without copying; write, patch, mkdir, move, delete change one object at a time with a version
/// check, a point backup and a publication that never silently overwrites a concurrent change.
/// ToolBroker owns identity, journal and approvals; this class owns paths, versions and NTFS.
/// The baseline names ListFiles/ReadFile/WriteFile stay as aliases of fs_list/fs_read/fs_write.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class FileToolExecutor(PermissionEvaluator permissions, RuntimeLog log, FileBackupStore? backups = null) : IToolExecutor
{
    /// <summary>Legacy ReadFile cap kept for old histories; fs_read reads ranges.</summary>
    public const int MaxReadChars = 100_000;
    public const int MaxWriteChars = 1_000_000;
    /// <summary>Whole-file operations (patch, legacy write preview) work only on files up to this size.</summary>
    public const long MaxWholeFileBytes = 16L << 20;
    /// <summary>fs_read returns the content version only up to this size; fs_stat always computes it.</summary>
    public const long MaxVersionOnReadBytes = 64L << 20;
    private const int MaxListEntries = 500;

    public IReadOnlySet<string> Operations { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "fs_stat", "fs_list", "fs_read", "fs_search", "fs_write", "fs_patch", "fs_mkdir", "fs_move", "fs_delete",
        Commands.Operations.ListFiles, Commands.Operations.ReadFile, Commands.Operations.WriteFile,
    };

    public FileHooks Hooks { get; } = new();

    /// <summary>Test hook for crash injection between the side effect and the result commit.</summary>
    internal Action<string>? AfterSideEffect { get; set; }
    /// <summary>Test hook for a path replaced between authorization and the actual file operation.</summary>
    internal Action<string>? BeforeSideEffect { get; set; }
    /// <summary>Test hook to try moving the destination directory while the verified handle is held.</summary>
    internal Action? AfterWriteParentVerified { get => Hooks.AfterParentVerified; set => Hooks.AfterParentVerified = value; }
    /// <summary>Test hook to try moving the temporary file after its opened handle is verified.</summary>
    internal Action<string>? AfterWriteTempVerified { get => Hooks.AfterTempVerified; set => Hooks.AfterTempVerified = value; }

    public PreparedToolOperation Prepare(RunContext context, AgentCommand command)
    {
        var op = Canonical(command.Operation);
        var p = new Payload(command.Payload);
        if (command.ExpectedVersion is not null)
            throw HarnessException.Invalid("Версия тикета не является версией файла: используйте expectedVersion внутри аргументов.");
        var runId = context.Run.Id;
        PreparedToolOperation Simple(string field, Need need, string description)
        {
            var decision = permissions.ResolvePath(runId, command.Operation, p.Str(field, 1000), need);
            return Prepared(command, decision, Normalized(p, (field, decision.Path.FullPath)), $"{description}: {decision.Path.FullPath}");
        }
        return op switch
        {
            "fs_stat" or "fs_list" or "fs_read" => Simple("path", Need.Read, op),
            "fs_search" => Simple("root", Need.Read, op),
            "fs_mkdir" => Simple("path", Need.Write, "Создать каталог"),
            "fs_write" => PrepareWrite(context, command, p),
            "fs_patch" => PreparePatch(context, command, p),
            "fs_move" => PrepareMove(context, command, p),
            "fs_delete" => PrepareDelete(context, command, p),
            _ => throw HarnessException.Denied("Инструмент не реализован."),
        };
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, AgentCommand command, CancellationToken ct)
    {
        var op = Canonical(command.Operation);
        var p = new Payload(command.Payload);
        try
        {
            var result = op switch
            {
                "fs_stat" => await StatAsync(context, command, p, ct),
                "fs_list" => List(context, command, p, ct),
                "fs_read" => await ReadAsync(context, command, p, ct),
                "fs_search" => Search(context, command, p, ct),
                "fs_write" => await WriteAsync(context, command, p, ct),
                "fs_patch" => await PatchAsync(context, command, p, ct),
                "fs_mkdir" => Mkdir(context, command, p),
                "fs_move" => await MoveAsync(context, command, p, ct),
                "fs_delete" => await DeleteAsync(context, command, p, ct),
                _ => throw HarnessException.Denied("Инструмент не реализован."),
            };
            Remember(context.Run.Run.Id, result);
            return result;
        }
        catch (Exception ex) when (ex is HarnessException or OperationCanceledException
            || !Mutating(op) && ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            // Reads never mutate; mutations convert every failure before publication themselves, so a
            // HarnessException or cancellation reaching this point is known to have changed nothing.
            throw new ToolNotExecutedException(ex.Message, ex, (ex as HarnessException)?.Code);
        }
    }

    /// <summary>
    /// Versions of files this run has seen (read, stat, written). Overwriting the very version it saw needs no explicit
    /// expectedVersion: that is exactly what the version check would allow, and a file changed by someone else still conflicts.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid Run, string Path), string> Seen = new();

    private static void Remember(Guid runId, ToolExecutionResult result)
    {
        // The result carries the resolved full path; a relative path in the command means nothing outside its grant.
        var data = JsonSerializer.SerializeToElement(result.Value, CommandJson.Options);
        var version = result.AfterVersion ?? result.BeforeVersion
            ?? (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null);
        if (version is null || version == FileVersion.Absent || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String)
            return;
        Seen[(runId, path.GetString()!)] = version;
    }

    internal static string? SeenVersion(Guid runId, string fullPath) => Seen.GetValueOrDefault((runId, fullPath));

    private static string Canonical(string operation) => ToolCatalog.LegacyAliases.GetValueOrDefault(operation) ?? operation;

    private static bool Mutating(string op) => ToolCatalog.Find(op)?.Mutating == true;

    private PathDecision Resolve(ToolExecutionContext context, AgentCommand command, string path, Need need) =>
        permissions.ResolvePath(context.Run.Run.Id, command.Operation, path, need, context.PolicyVersion);

    private FileTree Tree(PathDecision decision) => new(decision.Policy.Folders, permissions.IsProtected);

    private async Task<ToolExecutionResult> StatAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var decision = Resolve(context, command, p.Str("path", 1000), Need.Read);
        p.NoOtherFields();
        var path = decision.Path.FullPath;
        BeforeSideEffect?.Invoke(path);
        var tree = Tree(decision);
        if (Directory.Exists(path))
        {
            var entries = tree.List(path, 1, out var more);
            return new(new { path, type = "directory", hasEntries = entries.Count > 0 || more }, "Каталог");
        }
        if (!File.Exists(path))
            return new(new { path, type = "absent", version = FileVersion.Absent }, "Объекта нет");
        using var handle = tree.OpenFile(path);
        var (size, _, _) = Ntfs.Standard(handle);
        var attributes = Ntfs.Attributes(handle);
        var version = await Ntfs.VersionAsync(handle, ct);
        var stats = size <= MaxStatsBytes ? await TextStatsAsync(handle, size, ct) : null;
        return new(new
        {
            path, type = "file", size, lastWriteUtc = Ntfs.LastWriteUtc(handle), readOnly = attributes.HasFlag(FileAttributes.ReadOnly), version,
            chars = stats?.Chars, words = stats?.Words, lines = stats?.Lines,
        }, $"Файл, {size} байт" + (stats is { } t ? $", слов {t.Words}" : ""));
    }

    /// <summary>Text files up to this size get word and line counts in fs_stat.</summary>
    private const long MaxStatsBytes = 4 * 1024 * 1024;

    private static async Task<TextStats?> TextStatsAsync(SafeFileHandle handle, long size, CancellationToken ct)
    {
        var bytes = new byte[size];
        var read = size == 0 ? 0 : await RandomAccess.ReadAsync(handle, bytes, 0, ct);
        var head = bytes.AsSpan(0, Math.Min(read, 4096));
        if (head.IndexOf((byte)0) >= 0 && !TextDecoding.Detect(head).StartsWith("utf-16", StringComparison.Ordinal))
            return null; // binary content has no words
        var encoding = TextDecoding.Detect(head);
        return TextStats.Of(TextDecoding.Decode(bytes.AsSpan(TextDecoding.BomLength(encoding, head), read - TextDecoding.BomLength(encoding, head)),
            encoding, atEnd: true).Text);
    }

    private ToolExecutionResult List(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var decision = Resolve(context, command, p.Str("path", 1000), Need.Read);
        var depth = p.OptInt("depth", 1, 1, 5);
        var limit = p.OptInt("limit", command.Operation == Commands.Operations.ListFiles ? MaxListEntries : 200, 1, MaxListEntries);
        var cursorText = p.OptStr("cursor", 200);
        var cursor = cursorText is null ? 0 : int.TryParse(cursorText, out var n) && n >= 0 ? n : throw HarnessException.Invalid("Неверный cursor.");
        p.NoOtherFields();
        var root = decision.Path.FullPath;
        BeforeSideEffect?.Invoke(root);
        var tree = Tree(decision);
        var result = new List<object>();
        var skipped = 0;
        var queue = new Queue<(string Path, int Depth)>();
        queue.Enqueue((root, 1));
        var more = false;
        while (queue.Count > 0 && !(more && result.Count >= limit))
        {
            ct.ThrowIfCancellationRequested();
            var (dir, level) = queue.Dequeue();
            foreach (var e in tree.List(dir, 100_000, out var cut))
            {
                more |= cut;
                if (e.Directory && !e.Link && level < depth)
                    queue.Enqueue((e.FullPath, level + 1));
                if (skipped < cursor)
                {
                    skipped++;
                    continue;
                }
                if (result.Count >= limit)
                {
                    more = true;
                    break;
                }
                result.Add(new
                {
                    path = Path.GetRelativePath(root, e.FullPath), name = e.Name, type = e.Directory ? "directory" : "file", dir = e.Directory,
                    size = e.Size, link = e.Link,
                });
            }
        }
        var next = more ? (cursor + result.Count).ToString() : null;
        // Baseline field names are kept for ListFiles: "entries" and "truncated".
        return new(new { path = root, entries = result, truncated = next is not null, nextCursor = next }, $"Записей: {result.Count}", next is not null);
    }

    private async Task<ToolExecutionResult> ReadAsync(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var legacy = command.Operation == Commands.Operations.ReadFile;
        var decision = Resolve(context, command, p.Str("path", 1000), Need.Read);
        var offset = p.OptLong("offset", 0, 0, long.MaxValue);
        var cap = (int)Math.Min(decision.Policy.MaxToolOutputBytes, 256 * 1024);
        var length = legacy ? cap : p.OptInt("length", 64 * 1024, 1, 256 * 1024);
        var requested = p.OptStr("encoding", 20) ?? "auto";
        p.NoOtherFields();
        var path = decision.Path.FullPath;
        BeforeSideEffect?.Invoke(path);
        using var handle = Tree(decision).OpenFile(path);
        var total = Ntfs.Standard(handle).Size;
        var head = new byte[(int)Math.Min(4096, total)];
        var headLength = head.Length == 0 ? 0 : await RandomAccess.ReadAsync(handle, head, 0, ct);
        var encoding = requested == "auto" ? TextDecoding.Detect(head.AsSpan(0, headLength)) : requested;
        var start = Math.Max(offset, TextDecoding.BomLength(encoding, head.AsSpan(0, headLength)));
        if (encoding.StartsWith("utf-16", StringComparison.Ordinal) && start % 2 == 1)
            start++;
        var buffer = new byte[(int)Math.Max(0, Math.Min(Math.Min(length, cap), total - start))];
        var read = buffer.Length == 0 ? 0 : await RandomAccess.ReadAsync(handle, buffer, start, ct);
        var atEnd = start + read >= total;
        var decoded = TextDecoding.Decode(buffer.AsSpan(0, read), encoding, atEnd);
        var next = start + decoded.UsedBytes;
        var version = total <= MaxVersionOnReadBytes ? await Ntfs.VersionAsync(handle, ct) : null;
        var eof = next >= total;
        var whole = offset == 0 && eof ? TextStats.Of(decoded.Text) : null;
        return new(new
        {
            path, content = decoded.Text, offset = start + decoded.SkippedLeadingBytes, nextOffset = eof ? (long?)null : next, totalBytes = total,
            encoding = decoded.Encoding, version, eof, truncated = !eof, words = whole?.Words, lines = whole?.Lines,
        }, $"Прочитано символов: {decoded.Text.Length}", !eof) { BeforeVersion = version };
    }

    private ToolExecutionResult Search(ToolExecutionContext context, AgentCommand command, Payload p, CancellationToken ct)
    {
        var decision = Resolve(context, command, p.Str("root", 1000), Need.Read);
        var pattern = p.Str("pattern", 500);
        var regex = p.OptBool("regex", false);
        var caseSensitive = p.OptBool("caseSensitive", false);
        var glob = p.OptStr("glob", 200);
        var max = p.OptInt("maxResults", 100, 1, 500);
        var timeout = p.OptInt("timeoutSec", 30, 1, 120);
        p.NoOtherFields();
        if (!Directory.Exists(decision.Path.FullPath))
            throw HarnessException.Invalid("root должен быть каталогом.");
        BeforeSideEffect?.Invoke(decision.Path.FullPath);
        var result = FileSearch.Run(Tree(decision), decision.Path.FullPath, pattern, regex, caseSensitive, glob, max, TimeSpan.FromSeconds(timeout), ct);
        return new(result, $"Совпадений: {result.Matches.Count}, файлов: {result.FilesScanned}", result.Truncated || result.TimedOut);
    }

    private static PreparedToolOperation Prepared(AgentCommand command, PathDecision decision, JsonElement payload, string description,
        string preview = "", bool forceApproval = false) =>
        new(command with { Payload = payload }, decision.PolicyVersion, forceApproval || decision.Access == Access.Ask,
            JsonSerializer.Serialize(Safe(payload), CommandJson.Options), description, preview) { Target = decision.Path.FullPath };

    /// <summary>Normalized payload: the same fields with full paths and captured versions filled in; Core replays exactly this.</summary>
    private static JsonElement Normalized(Payload p, params (string Field, object? Value)[] overrides)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in p.Root.EnumerateObject())
            map[property.Name] = property.Value.Clone();
        foreach (var (field, value) in overrides)
        {
            if (value is null)
                map.Remove(field);
            else
                map[field] = value;
        }
        return JsonSerializer.SerializeToElement(map, CommandJson.Options);
    }

    /// <summary>Display copy of arguments: file content is replaced by its size and hash prefix.</summary>
    private static object Safe(JsonElement payload)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in payload.EnumerateObject())
        {
            if (property.Name is "content" or "patch" && property.Value.ValueKind == JsonValueKind.String)
            {
                var text = property.Value.GetString()!;
                map[property.Name + "Chars"] = text.Length;
                map[property.Name + "Sha"] = FileVersion.Of(System.Text.Encoding.UTF8.GetBytes(text))[7..23];
            }
            else
                map[property.Name] = property.Value.Clone();
        }
        return map;
    }
}
