using System.Runtime.Versioning;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools;

/// <summary>
/// Per-agent permissions v2 (deny by default). Shell profiles are refused until an OS isolation for
/// shell is verified; third-party MCP servers are not offered; the application's own data and the
/// agents' private working folders can never be granted.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PolicyEditor(IHarnessStore store, RuntimeLog log, IReadOnlyList<string> forbiddenRoots,
    Func<string, bool>? isShellProfileAdmitted = null)
{
    public const long MaxBackupBytesLimit = 100L << 30;

    public PermissionPolicy Get(Guid agentId) => store.Read(s => s.Settings.GetPolicy(agentId));

    public IReadOnlyList<TeamFolder> GetTeamFolders(Guid teamId) => store.Read(s => TeamFolders.List(s, teamId));

    /// <summary>Team working folders: the same path checks as for one employee, then written into every employee's rights.</summary>
    public IReadOnlyList<TeamFolder> SaveTeamFolders(Guid teamId, IReadOnlyList<TeamFolder> draft)
    {
        if (draft.Any(f => !Enum.IsDefined(f.Read) || !Enum.IsDefined(f.Write) || !Enum.IsDefined(f.Delete)))
            throw HarnessException.Invalid("Недопустимое значение права.");
        var clean = draft.Select(f => f with { Path = PathGuard.ValidateGrantRoot(f.Path), Purpose = f.Purpose.Trim() }).ToList();
        if (clean.Any(f => f.Purpose.Length > 200))
            throw HarnessException.Invalid("Назначение папки - до 200 символов.");
        if (clean.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw HarnessException.Invalid($"Каталог {duplicate.Key} указан дважды.");
        foreach (var f in clean)
            foreach (var forbidden in forbiddenRoots.Select(PathGuard.Normalize))
                if (PathGuard.IsInside(forbidden, f.Path) || PathGuard.IsInside(f.Path, forbidden))
                    throw HarnessException.Denied($"Каталог {f.Path} пересекается с данными приложения или личными каталогами агентов.");
        return store.Write(s =>
        {
            var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
            var changed = TeamFolders.Replace(s, teamId, clean);
            log.Emit(s, new EventScope(teamId), EventTypes.TeamChanged,
                $"Папки команды {team.Name}: {clean.Count}, права обновлены у {changed} сотрудников", byUser: true,
                details: clean.Select(f => new { f.Path, f.Purpose, read = f.Read.ToString(), write = f.Write.ToString(), delete = f.Delete.ToString() }));
            return (IReadOnlyList<TeamFolder>)clean;
        });
    }

    public PermissionPolicy Save(Guid agentId, PermissionPolicy draft, long expectedVersion)
    {
        if (draft.ShellProfiles.FirstOrDefault(p => isShellProfileAdmitted?.Invoke(p) != true) is { } shell)
            throw HarnessException.Denied($"Профиль команды {shell} недоступен: изоляция shell на уровне ОС для него не подтверждена (ТЗ 13, раздел 13).");
        if (draft.McpServers.Count > 0)
            throw HarnessException.Denied("Сторонние MCP-серверы не поддерживаются: доступен только мост инструментов харнеса.");
        if (draft.MaxBackupBytesPerRun is < 1 or > MaxBackupBytesLimit || draft.MaxToolOutputBytes is < 4096 or > 4 * 1024 * 1024)
            throw HarnessException.Invalid("Квоты: резервные копии 1 байт - 100 ГБ на запуск, вывод инструмента 4 КБ - 4 МБ.");
        if (!Enum.IsDefined(draft.Mode) || draft.Folders.Any(f => !Enum.IsDefined(f.Read) || !Enum.IsDefined(f.Write) || !Enum.IsDefined(f.Delete))
            || !Enum.IsDefined(draft.Git.Stage) || !Enum.IsDefined(draft.Git.Commit))
            throw HarnessException.Invalid("Недопустимое значение режима или права.");
        var clean = draft.Folders.Select(f => f with { Path = PathGuard.ValidateGrantRoot(f.Path) }).ToList();
        if (clean.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } duplicate)
            throw HarnessException.Invalid($"Каталог {duplicate.Key} указан дважды.");
        foreach (var f in clean)
        {
            foreach (var forbidden in forbiddenRoots.Select(PathGuard.Normalize))
            {
                if (PathGuard.IsInside(forbidden, f.Path) || PathGuard.IsInside(f.Path, forbidden))
                    throw HarnessException.Denied($"Каталог {f.Path} пересекается с данными приложения или личными каталогами агентов.");
            }
        }
        return store.Write(s =>
        {
            var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
            var current = s.Settings.GetPolicy(agentId);
            if (current.Version != expectedVersion)
                throw HarnessException.Conflict("Права изменены в другом окне. Обновите вкладку.");
            var policy = draft with { AgentId = agentId, Folders = clean, McpServers = [], Version = current.Version + 1 };
            s.Settings.UpsertPolicy(policy);
            log.Emit(s, new EventScope(agent.TeamId, agentId), EventTypes.TeamChanged,
                $"Изменены права {agent.Name}: каталогов {clean.Count}, режим {policy.Mode}", byUser: true,
                details: new
                {
                    folders = clean.Select(f => new { f.Path, read = f.Read.ToString(), write = f.Write.ToString(), delete = f.Delete.ToString() }),
                    git = new { policy.Git.Read, stage = policy.Git.Stage.ToString(), commit = policy.Git.Commit.ToString() },
                    mode = policy.Mode.ToString(), policy.ShellProfiles, policy.MaxBackupBytesPerRun, policy.MaxToolOutputBytes,
                });
            return policy;
        });
    }
}
