using System.Text.Json;
using Harness.Core.Model;

namespace Harness.Core.Tools;

/// <summary>Which policy right a tool needs. The tool list of a run is derived from these rights only.</summary>
public enum ToolRight { Read, Write, Delete, GitRead, GitStage, GitCommit, Shell }

/// <summary>Strictly typed tool of spec 13 section 7: one JSON schema for MCP, HTTP function calls and JSON commands.</summary>
public sealed record ToolDefinition(string Name, string Description, string InputSchema, ToolRight Right, bool Mutating)
{
    public JsonElement Schema { get; } = JsonDocument.Parse(InputSchema).RootElement.Clone();
}

/// <summary>
/// The closed set of broker tools v1. Not offered at all: raw exec, git reset/clean/push/rebase/force,
/// ACL changes, package publish and multi-file "atomic" commands without a real transaction.
/// </summary>
public static class ToolCatalog
{
    private static readonly string PathProp = P("path", """{"type":"string","minLength":1,"maxLength":1000}""");
    private static readonly string VersionProp = P("expectedVersion", """{"type":"string","minLength":1,"maxLength":200}""");
    private static readonly string RepoProp = P("repo", """{"type":"string","minLength":1,"maxLength":1000}""");
    private static readonly string PathsProp = P("paths", """{"type":"array","maxItems":200,"items":{"type":"string","minLength":1,"maxLength":1000}}""");

    public static readonly IReadOnlyList<ToolDefinition> All =
    [
        new("fs_list", "Список файлов и папок каталога. depth - глубина (1-5), cursor - продолжение страницы.",
            Obj(PathProp, P("depth", """{"type":"integer","minimum":1,"maximum":5}"""),
                P("limit", """{"type":"integer","minimum":1,"maximum":500}"""), P("cursor", """{"type":"string","maxLength":200}""")).Req("path"),
            ToolRight.Read, false),
        new("fs_stat", "Сведения о файле или папке: тип, размер, время изменения и версия содержимого для expectedVersion.",
            Obj(PathProp).Req("path"), ToolRight.Read, false),
        new("fs_read", "Читает текстовый файл диапазоном байт (offset, length до 256 КБ). Возвращает текст, nextOffset и версию.",
            Obj(PathProp, P("offset", """{"type":"integer","minimum":0}"""), P("length", """{"type":"integer","minimum":1,"maximum":262144}"""),
                P("encoding", """{"type":"string","enum":["auto","utf-8","utf-16le","utf-16be","windows-1251","latin1"]}""")).Req("path"),
            ToolRight.Read, false),
        new("fs_search", "Поиск текста в файлах под root. Без копирования проекта, с лимитом результатов и тайм-аутом.",
            Obj(P("root", """{"type":"string","minLength":1,"maxLength":1000}"""), P("pattern", """{"type":"string","minLength":1,"maxLength":500}"""),
                P("regex", """{"type":"boolean"}"""), P("caseSensitive", """{"type":"boolean"}"""), P("glob", """{"type":"string","maxLength":200}"""),
                P("maxResults", """{"type":"integer","minimum":1,"maximum":500}"""), P("timeoutSec", """{"type":"integer","minimum":1,"maximum":120}"""))
                .Req("root", "pattern"),
            ToolRight.Read, false),
        new("fs_write", "Записывает файл целиком или (append=true) дописывает content в конец. Для существующего файла нужен expectedVersion из " +
            "fs_stat/fs_read или из ответа прошлой записи; createOnly не перезаписывает. Большой текст пиши частями: раздел за ход с append.",
            Obj(PathProp, P("content", """{"type":"string","maxLength":1000000}"""), VersionProp, P("createOnly", """{"type":"boolean"}"""),
                P("append", """{"type":"boolean"}"""))
                .Req("path", "content"),
            ToolRight.Write, true),
        new("fs_patch", "Меняет часть файла. Проще всего edits: точные замены [{\"old\":\"фрагмент из файла\",\"new\":\"на что заменить\"}], " +
            "каждый old встречается в файле ровно один раз. Или patch: unified diff. Нужен expectedVersion; неоднозначная правка отклоняется.",
            Obj(PathProp, P("patch", """{"type":"string","minLength":1,"maxLength":1000000}"""),
                P("edits", """{"type":"array","minItems":1,"maxItems":200,"items":{"type":"object","properties":{"old":{"type":"string","minLength":1},"new":{"type":"string"}},"required":["old","new"]}}"""),
                VersionProp).Req("path", "expectedVersion"),
            ToolRight.Write, true),
        new("fs_mkdir", "Создаёт каталог (и недостающие родительские в пределах разрешённой папки).",
            Obj(PathProp).Req("path"), ToolRight.Write, true),
        new("fs_move", "Переносит или переименовывает файл. Назначение не должно существовать; права нужны на обе стороны.",
            Obj(P("source", """{"type":"string","minLength":1,"maxLength":1000}"""), P("destination", """{"type":"string","minLength":1,"maxLength":1000}"""),
                VersionProp).Req("source", "destination"),
            ToolRight.Write, true),
        new("fs_delete", "Удаляет файл (с expectedVersion) или пустой каталог. recursive=true удаляет дерево только по манифесту и с подтверждением пользователя.",
            Obj(PathProp, P("recursive", """{"type":"boolean"}"""), VersionProp).Req("path"),
            ToolRight.Delete, true),
        new("git_status", "Состояние рабочего дерева Git (ветка, HEAD, изменённые файлы).",
            Obj(RepoProp).Req("repo"), ToolRight.GitRead, false),
        new("git_diff", "Diff рабочего дерева или индекса (staged=true), опционально по путям.",
            Obj(RepoProp, PathsProp, P("staged", """{"type":"boolean"}""")).Req("repo"), ToolRight.GitRead, false),
        new("git_log", "Последние коммиты текущей ветки.",
            Obj(RepoProp, P("maxCount", """{"type":"integer","minimum":1,"maximum":100}""")).Req("repo"), ToolRight.GitRead, false),
        new("git_stage", "Добавляет указанные файлы в индекс Git.",
            Obj(RepoProp, PathsProp).Req("repo", "paths"), ToolRight.GitStage, true),
        new("git_commit", "Создаёт коммит из индекса. expectedHead защищает от параллельного изменения ветки.",
            Obj(RepoProp, P("message", """{"type":"string","minLength":1,"maxLength":5000}"""), P("expectedHead", """{"type":"string","maxLength":64}"""))
                .Req("repo", "message"),
            ToolRight.GitCommit, true),
        new("shell_run", "Запускает проверенный профиль команды (например dotnet-test) в изолированной среде.",
            Obj(P("commandProfileId", """{"type":"string","minLength":1,"maxLength":100}"""),
                P("args", """{"type":"array","maxItems":50,"items":{"type":"string","maxLength":1000}}"""),
                P("cwd", """{"type":"string","minLength":1,"maxLength":1000}"""), P("timeoutSec", """{"type":"integer","minimum":1,"maximum":3600}"""))
                .Req("commandProfileId", "cwd"),
            ToolRight.Shell, true),
    ];

    /// <summary>Baseline JSON-protocol names kept for old histories and JSON-only adapters.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyAliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ListFiles"] = "fs_list",
        ["ReadFile"] = "fs_read",
        ["WriteFile"] = "fs_write",
    };

    private static readonly Dictionary<string, ToolDefinition> ByName = All.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public static ToolDefinition? Find(string name) =>
        ByName.GetValueOrDefault(LegacyAliases.GetValueOrDefault(name) ?? name);

    public static bool IsTool(string operation) => Find(operation) is not null;

    /// <summary>A right is granted when at least one place allows or asks for it. Shell also needs a verified sandbox.</summary>
    public static bool IsGranted(PermissionPolicy policy, string operation) => Find(operation) is { } tool && tool.Right switch
    {
        ToolRight.Read => policy.Folders.Any(f => f.Read != Access.Deny),
        ToolRight.Write => policy.Folders.Any(f => f.Write != Access.Deny),
        ToolRight.Delete => policy.Folders.Any(f => f.Delete != Access.Deny),
        ToolRight.GitRead => policy.Git.Read && policy.Folders.Any(f => f.Read != Access.Deny),
        ToolRight.GitStage => policy.Git.Stage != Access.Deny && policy.Folders.Any(f => f.Write != Access.Deny),
        ToolRight.GitCommit => policy.Git.Commit != Access.Deny && policy.Folders.Any(f => f.Write != Access.Deny),
        ToolRight.Shell => policy.ShellProfiles.Count > 0,
        _ => false,
    };

    private static string P(string name, string schema) => "\"" + name + "\":" + schema;

    private static string Obj(params string[] properties) =>
        """{"type":"object","additionalProperties":false,"properties":{""" + string.Join(",", properties) + "}}";

    private static string Req(this string schema, params string[] required) =>
        schema[..^1] + ""","required":[""" + string.Join(",", required.Select(r => "\"" + r + "\"")) + "]}";
}
