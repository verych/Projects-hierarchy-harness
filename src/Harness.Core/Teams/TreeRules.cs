using Harness.Core.Model;

namespace Harness.Core.Teams;

/// <summary>Pure invariants of the employee tree (spec 01). Iterative walks: no recursion depth limit.</summary>
public static class TreeRules
{
    public static IReadOnlyList<Agent> DirectChildren(IEnumerable<Agent> agents, Guid parentId) =>
        agents.Where(a => a.ParentId == parentId && !a.IsArchived).ToList();

    /// <summary>The agent and all its non-archived descendants, breadth first.</summary>
    public static IReadOnlyList<Agent> Subtree(IReadOnlyList<Agent> agents, Guid rootId)
    {
        var byParent = agents.Where(a => !a.IsArchived && a.ParentId is not null).ToLookup(a => a.ParentId!.Value);
        var start = agents.FirstOrDefault(a => a.Id == rootId);
        if (start is null)
            return [];
        var result = new List<Agent> { start };
        var queue = new Queue<Guid>([rootId]);
        var seen = new HashSet<Guid> { rootId };
        while (queue.Count > 0)
        {
            foreach (var child in byParent[queue.Dequeue()])
            {
                if (!seen.Add(child.Id))
                    continue; // corrupted cycle in data must not hang the walk
                result.Add(child);
                queue.Enqueue(child.Id);
            }
        }
        return result;
    }

    public static bool IsInSubtree(IReadOnlyList<Agent> agents, Guid subtreeRootId, Guid candidateId) =>
        Subtree(agents, subtreeRootId).Any(a => a.Id == candidateId);

    /// <summary>Returns a user-facing reason why the move is invalid, or null when it is allowed.</summary>
    public static string? ValidateMove(IReadOnlyList<Agent> teamAgents, Agent agent, Agent? newParent)
    {
        if (agent.ParentId is null)
            return "Корневого сотрудника нельзя переподчинить.";
        if (newParent is null)
            return "Новый руководитель не найден.";
        if (newParent.TeamId != agent.TeamId)
            return "Нельзя переподчинить сотрудника руководителю из другой команды.";
        if (newParent.IsArchived)
            return "Новый руководитель удалён (в архиве).";
        if (newParent.Id == agent.Id)
            return "Сотрудник не может подчиняться самому себе.";
        if (IsInSubtree(teamAgents, agent.Id, newParent.Id))
            return "Нельзя переподчинить сотрудника его собственному подчинённому: появится цикл.";
        if (newParent.Id == agent.ParentId)
            return "Сотрудник уже подчиняется этому руководителю.";
        return null;
    }

    /// <summary>Exactly one non-archived root with ParentId = null, all parents inside the team, no cycles.</summary>
    public static string? ValidateTeam(Team team, IReadOnlyList<Agent> agents)
    {
        var live = agents.Where(a => !a.IsArchived).ToList();
        var roots = live.Where(a => a.ParentId is null).ToList();
        if (roots.Count != 1)
            return $"В команде должен быть ровно один корень, найдено {roots.Count}.";
        if (roots[0].Id != team.RootAgentId)
            return "RootAgentId команды не совпадает с корнем дерева.";
        var ids = live.Select(a => a.Id).ToHashSet();
        if (live.Any(a => a.ParentId is { } p && !ids.Contains(p)))
            return "У сотрудника руководитель вне команды или в архиве.";
        if (Subtree(live, roots[0].Id).Count != live.Count)
            return "Дерево содержит цикл или оторванную ветку.";
        return null;
    }
}
