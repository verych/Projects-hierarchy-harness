using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Runtime;

namespace Harness.Core.Teams;

public sealed record AgentUpdate
{
    public Guid AgentId { get; init; }
    public long ExpectedConfigVersion { get; init; }
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";
    public string RoleDescription { get; init; } = "";
    public string Instructions { get; init; } = "";
    public string ProviderId { get; init; } = "";
    public Guid? ProfileId { get; init; }
    public string ModelId { get; init; } = "";
    public ModelSettings Model { get; init; } = new();
    public RunSettings Run { get; init; } = new();
    public ContextSettings Context { get; init; } = new();
    public bool IsEnabled { get; init; } = true;
}

public sealed record CanvasPosition(Guid AgentId, double X, double Y);

/// <summary>
/// Structural and settings operations of the designer. Every check runs in Core inside the
/// write transaction, independently of what the UI allowed (spec 02, 09 #25).
/// </summary>
public sealed class TeamEditor(IHarnessStore store, RuntimeLog log, ProviderRegistry providers)
{
    public Team CreateTeam(string name, string rootName = "Заказчик", string rootRole = "Руководитель")
    {
        RequireText(name, "Название команды");
        return store.Write(s =>
        {
            var team = new Team { Id = Guid.NewGuid(), Name = name.Trim(), Version = 1, CreatedAt = s.Now };
            var root = NewAgent(team.Id, null, rootName, rootRole, s.Now);
            team.RootAgentId = root.Id;
            s.Teams.InsertTeam(team);
            s.Teams.InsertAgent(root);
            log.Emit(s, new(team.Id, root.Id), EventTypes.TeamChanged, $"Создана команда \"{team.Name}\"", byUser: true);
            return team;
        });
    }

    public void RenameTeam(Guid teamId, string name)
    {
        RequireText(name, "Название команды");
        store.Write(s =>
        {
            var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
            team.Name = name.Trim();
            s.Teams.UpdateTeam(team);
            return log.Emit(s, new(team.Id), EventTypes.TeamChanged, $"Команда переименована в \"{team.Name}\"", byUser: true);
        });
    }

    public Agent AddAgent(Guid parentId, string name, string role)
    {
        RequireText(name, "Имя");
        return store.Write(s =>
        {
            var parent = LiveAgent(s, parentId);
            var siblings = TreeRules.DirectChildren(s.Teams.ListAgents(parent.TeamId, false), parent.Id).Count;
            var agent = NewAgent(parent.TeamId, parent.Id, name, role, s.Now);
            agent.CanvasX = parent.CanvasX + siblings * 220;
            agent.CanvasY = parent.CanvasY + 160;
            s.Teams.InsertAgent(agent);
            Tools.TeamFolders.GrantTo(s, agent);
            BumpTeam(s, parent.TeamId);
            log.Emit(s, new(agent.TeamId, agent.Id), EventTypes.TeamChanged, $"Добавлен сотрудник {agent.Name} в подчинение {parent.Name}", byUser: true);
            return agent;
        });
    }

    public Agent UpdateAgent(AgentUpdate u)
    {
        RequireText(u.Name, "Имя");
        return store.Write(s =>
        {
            var agent = LiveAgent(s, u.AgentId);
            if (agent.ConfigVersion != u.ExpectedConfigVersion)
                throw HarnessException.Conflict("Настройки сотрудника уже изменены в другом окне. Обновите карточку.");
            if (!ProviderIds.All.Contains(u.ProviderId))
                throw HarnessException.Invalid($"Неизвестный провайдер \"{u.ProviderId}\".");

            var candidate = Apply(agent, u);
            var errors = ModelSettingsValidator.ValidateRun(u.Run).ToList();
            errors.AddRange(ModelSettingsValidator.Validate(u.ModelId, u.Model, providers.Capabilities(s, candidate)));
            if (errors.Count > 0)
                throw HarnessException.Invalid(string.Join(" ", errors));

            candidate.ConfigVersion = agent.ConfigVersion + 1;
            s.Teams.UpdateAgent(candidate);
            log.Emit(s, new(agent.TeamId, agent.Id), EventTypes.TeamChanged,
                $"Изменены настройки {candidate.Name} (версия {candidate.ConfigVersion}); применятся со следующего запуска", byUser: true);
            return candidate;
        });
    }

    public void SetLayout(IReadOnlyList<CanvasPosition> positions) => store.Write(s =>
    {
        foreach (var p in positions)
        {
            var agent = s.Teams.GetAgent(p.AgentId);
            if (agent is null || agent.IsArchived)
                continue;
            agent.CanvasX = p.X;
            agent.CanvasY = p.Y;
            s.Teams.UpdateAgent(agent);
        }
        return 0;
    });

    /// <summary>Preview for drag and drop; the real move re-checks everything in its own transaction.</summary>
    public string? CheckMove(Guid agentId, Guid newParentId) => store.Read(s => MoveProblem(s, agentId, newParentId));

    public void MoveAgent(Guid agentId, Guid newParentId) => store.Write(s =>
    {
        if (MoveProblem(s, agentId, newParentId) is { } problem)
            throw HarnessException.Busy(problem);
        var agent = LiveAgent(s, agentId);
        var oldParent = agent.ParentId;
        agent.ParentId = newParentId;
        s.Teams.UpdateAgent(agent);
        BumpTeam(s, agent.TeamId);
        return log.Emit(s, new(agent.TeamId, agent.Id), EventTypes.TeamChanged,
            $"{agent.Name} переподчинён новому руководителю", details: new { oldParent, newParentId }, byUser: true);
    });

    /// <summary>Logical delete. withSubtree=false re-parents direct children to the deleted agent's parent.</summary>
    public void ArchiveAgent(Guid agentId, bool withSubtree) => store.Write(s =>
    {
        var agent = LiveAgent(s, agentId);
        if (agent.ParentId is null)
            throw HarnessException.Invalid("Корень нельзя удалить отдельно. Удалите (архивируйте) команду целиком.");
        var agents = s.Teams.ListAgents(agent.TeamId, false);
        var subtree = TreeRules.Subtree(agents, agent.Id);
        if (WorkGuard.FindBlockingWork(s, subtree.Select(a => a.Id).ToList()) is { } busy)
            throw HarnessException.Busy(busy + " Сначала завершите или отмените работу.");

        var archived = withSubtree ? subtree : [agent];
        foreach (var child in withSubtree ? [] : TreeRules.DirectChildren(agents, agent.Id))
        {
            child.ParentId = agent.ParentId;
            s.Teams.UpdateAgent(child);
        }
        foreach (var a in archived)
        {
            a.IsArchived = true;
            a.IsEnabled = false;
            s.Teams.UpdateAgent(a);
        }
        BumpTeam(s, agent.TeamId);
        return log.Emit(s, new(agent.TeamId, agent.Id), EventTypes.TeamChanged,
            withSubtree ? $"Удалено поддерево {agent.Name} ({archived.Count} сотр.)" : $"Удалён {agent.Name}, прямые подчинённые переподчинены",
            byUser: true);
    });

    /// <summary>Copies settings only. Never sessions, history, memory or permissions.</summary>
    public Agent DuplicateSettings(Guid agentId) => store.Write(s =>
    {
        var source = LiveAgent(s, agentId);
        if (source.ParentId is null)
            throw HarnessException.Invalid("Корень не дублируется: в команде ровно один корень.");
        var copy = NewAgent(source.TeamId, source.ParentId, source.Name + " (копия)", source.Role, s.Now);
        copy.RoleDescription = source.RoleDescription;
        copy.Instructions = source.Instructions;
        copy.ProviderId = source.ProviderId;
        copy.ProfileId = source.ProfileId;
        copy.ModelId = source.ModelId;
        copy.Model = source.Model;
        copy.Run = source.Run;
        copy.Context = source.Context;
        copy.CanvasX = source.CanvasX + 40;
        copy.CanvasY = source.CanvasY + 40;
        s.Teams.InsertAgent(copy);
        BumpTeam(s, source.TeamId);
        log.Emit(s, new(copy.TeamId, copy.Id), EventTypes.TeamChanged,
            $"Скопированы настройки {source.Name}; права доступа не копируются и задаются отдельно", byUser: true);
        return copy;
    });

    public void ArchiveTeam(Guid teamId) => store.Write(s =>
    {
        var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
        var agents = s.Teams.ListAgents(teamId, false);
        if (WorkGuard.FindBlockingWork(s, agents.Select(a => a.Id).ToList()) is { } busy)
            throw HarnessException.Busy(busy + " Сначала завершите или отмените работу команды.");
        foreach (var a in agents)
        {
            a.IsArchived = true;
            a.IsEnabled = false;
            s.Teams.UpdateAgent(a);
        }
        team.IsArchived = true;
        team.Version++;
        s.Teams.UpdateTeam(team);
        return log.Emit(s, new(team.Id), EventTypes.TeamChanged, $"Команда \"{team.Name}\" перенесена в архив", byUser: true);
    });

    private static string? MoveProblem(IDataSession s, Guid agentId, Guid newParentId)
    {
        var agent = s.Teams.GetAgent(agentId);
        if (agent is null || agent.IsArchived)
            return "Сотрудник не найден.";
        var agents = s.Teams.ListAgents(agent.TeamId, false);
        if (TreeRules.ValidateMove(agents, agent, s.Teams.GetAgent(newParentId)) is { } invalid)
            return invalid;
        var subtree = TreeRules.Subtree(agents, agent.Id).Select(a => a.Id).ToList();
        if (WorkGuard.FindBlockingWork(s, subtree) is { } busy)
            return busy + " Пауза не снимает блокировку: завершите или отмените затронутую работу.";
        return null;
    }

    private static Agent Apply(Agent a, AgentUpdate u) => new()
    {
        Id = a.Id, TeamId = a.TeamId, ParentId = a.ParentId, Name = u.Name.Trim(), Role = u.Role.Trim(),
        RoleDescription = u.RoleDescription, Instructions = u.Instructions, ProviderId = u.ProviderId,
        ProfileId = u.ProfileId, ModelId = u.ModelId.Trim(), Model = u.Model, Run = u.Run, Context = u.Context,
        IsEnabled = u.IsEnabled, IsArchived = a.IsArchived, ConfigVersion = a.ConfigVersion,
        CanvasX = a.CanvasX, CanvasY = a.CanvasY, CreatedAt = a.CreatedAt,
    };

    private static Agent NewAgent(Guid teamId, Guid? parentId, string name, string role, DateTime now) => new()
    {
        Id = Guid.NewGuid(), TeamId = teamId, ParentId = parentId, Name = name.Trim(), Role = role.Trim(),
        ProviderId = ProviderIds.Test, ModelId = "scripted", CreatedAt = now,
    };

    private static Agent LiveAgent(IDataSession s, Guid id)
    {
        var a = s.Teams.GetAgent(id);
        return a is null || a.IsArchived ? throw HarnessException.NotFound("Сотрудник") : a;
    }

    private static void BumpTeam(IDataSession s, Guid teamId)
    {
        var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
        if (team.IsArchived)
            throw HarnessException.Invalid("Команда в архиве и не редактируется.");
        team.Version++;
        s.Teams.UpdateTeam(team);
        if (TreeRules.ValidateTeam(team, s.Teams.ListAgents(teamId, false)) is { } broken)
            throw HarnessException.Invalid(broken);
    }

    private static void RequireText(string value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw HarnessException.Invalid($"{field}: обязательно для заполнения.");
        if (value.Length > 200)
            throw HarnessException.Invalid($"{field}: не длиннее 200 символов.");
    }
}
