using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tickets;

/// <summary>
/// First phase of Cancel/Fail/Reassign: validate authority and Version, record a pending action and
/// block new work. The scheduler stops affected runs and completes the action later in
/// <see cref="Runtime.TicketActionExecutor"/>. A second concurrent action on the ticket is rejected.
/// </summary>
public sealed class TicketControl(RuntimeLog log, TicketWorkflow workflow)
{
    public PendingTicketAction Request(IDataSession s, Ticket t, TicketActionKind kind, string reason,
        PartyKind by, Guid? byAgentId, Guid? newAgentId, long? expectedVersion)
    {
        if (t.IsTerminal)
            throw HarnessException.Invalid($"Тикет уже закрыт ({t.Status}).");
        if (expectedVersion is { } v && v != t.Version)
            throw HarnessException.Conflict($"Тикет изменился (версия {t.Version}, ожидалась {v}). Прочитайте его заново.");
        RequireAuthority(t, by, byAgentId);
        if (string.IsNullOrWhiteSpace(reason))
            throw HarnessException.Invalid("Укажите причину.");
        if (s.Tickets.GetAction(t.Id) is { } existing)
            throw HarnessException.Conflict($"Над тикетом уже выполняется действие {existing.Action}. Дождитесь его завершения.");
        if (kind == TicketActionKind.Reassign)
            PrecheckCandidate(s, t, newAgentId);

        var action = new PendingTicketAction(t.Id, kind, reason.Trim(), by == PartyKind.User ? "user" : "agent", byAgentId,
            newAgentId, t.Version, s.Now);
        s.Tickets.InsertAction(action);
        var blockReason = kind switch
        {
            TicketActionKind.Reassign => "ReassignmentPending: остановка прежнего исполнителя",
            TicketActionKind.Cancel => "Отмена: ожидание остановки запусков",
            _ => "Прекращение: ожидание остановки запусков",
        };
        workflow.Block(s, t, blockReason, action.Initiator);
        log.Emit(s, EventScope.Of(t), EventTypes.TicketStatusChanged, $"{t.Title}: запрошено {kind} ({reason})",
            details: new { action = kind.ToString(), newAgentId }, byUser: by == PartyKind.User);
        return action;
    }

    /// <summary>
    /// Retry of a terminal ticket creates a new linked ticket along the same allowed route. When the old
    /// parent ticket is closed, the new request has to come through the current chain of managers.
    /// </summary>
    public Ticket RetryTerminal(IDataSession s, Ticket old, PartyKind by, Guid? byAgentId, AppLimits limits)
    {
        if (!old.IsTerminal)
            throw HarnessException.Invalid("Повтор как новая задача доступен только для закрытого тикета.");
        var brief = new NewTicket(old.Title, old.Description, old.AcceptanceCriteria, old.Priority);
        if (old.Origin == TicketOrigin.User)
        {
            if (by != PartyKind.User)
                throw HarnessException.Denied("Повтор корневого поручения создаёт пользователь.");
            var team = s.Teams.GetTeam(old.TeamId) ?? throw HarnessException.NotFound("Команда");
            return workflow.CreateRoot(s, team, brief, limits, retryOf: old.Id);
        }

        RequireAuthority(old, by, byAgentId);
        var parent = s.Tickets.Get(old.ParentTicketId!.Value)!;
        if (parent.IsTerminal || parent.AssignedToAgentId != old.CreatedByAgentId)
            throw HarnessException.Invalid("Родительская задача уже закрыта: новое поручение создаётся через актуальную цепочку руководителей.");
        var creator = s.Teams.GetAgent(old.CreatedByAgentId!.Value)!;
        var assignee = s.Teams.GetAgent(old.AssignedToAgentId)!;
        return workflow.CreateChild(s, parent, creator, assignee, brief, [], retryOf: old.Id);
    }

    /// <summary>Candidate is validated before stopping the old work, and again at the atomic switch.</summary>
    public static Agent PrecheckCandidate(IDataSession s, Ticket t, Guid? newAgentId)
    {
        if (t.Origin == TicketOrigin.User)
            throw HarnessException.Invalid("Корневой тикет не переназначается другому агенту: восстановите корень или измените его настройки.");
        var creator = s.Teams.GetAgent(t.CreatedByAgentId!.Value) ?? throw HarnessException.NotFound("Постановщик");
        var candidate = newAgentId is { } id ? s.Teams.GetAgent(id) : null;
        if (candidate is null || !TicketAccess.IsDirectReport(creator, candidate))
            throw HarnessException.Denied("Новым исполнителем может быть только непосредственный подчинённый постановщика.");
        if (candidate.Id == t.AssignedToAgentId)
            throw HarnessException.Invalid("Тикет уже назначен этому сотруднику.");
        if (!candidate.IsEnabled)
            throw HarnessException.Invalid($"Сотрудник {candidate.Name} отключён.");
        return candidate;
    }

    private static void RequireAuthority(Ticket t, PartyKind by, Guid? byAgentId)
    {
        if (by == PartyKind.User)
            return; // administrative action, audited as ByUser
        if (by != PartyKind.Agent || t.Origin != TicketOrigin.Agent || t.CreatedByAgentId != byAgentId)
            throw HarnessException.Denied("Это решение принимает постановщик тикета.");
    }

    /// <summary>Ids of agents whose runs must stop for this action: assignees of the ticket and its open subtree.</summary>
    public static IReadOnlyList<Ticket> OpenSubtree(IDataSession s, Ticket root)
    {
        var result = new List<Ticket>();
        var queue = new Queue<Ticket>([root]);
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            if (t.IsTerminal)
                continue;
            result.Add(t);
            foreach (var c in s.Tickets.ListChildren(t.Id))
                queue.Enqueue(c);
        }
        return result;
    }
}
