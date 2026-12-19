using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Runtime;

/// <summary>
/// Maps an inbox entry to the ticket the recipient works on: its own assignment, or for messages
/// from a direct report, the parent ticket the recipient is assigned to. Stale epochs are dropped.
/// </summary>
public static class Routing
{
    public readonly record struct Target(Guid? TicketId, bool Drop, string Reason);

    public static Target ContextTicketFor(IDataSession s, PendingMessage p)
    {
        var t = s.Tickets.Get(p.TicketId);
        if (t is null)
            return new(null, true, "тикет не найден");
        if (t.AssignedToAgentId == p.RecipientAgentId)
        {
            if (p.AssignmentEpoch != t.AssignmentEpoch)
                return new(null, true, "назначение сменилось");
            return t.IsTerminal ? new(null, true, "тикет закрыт") : new(t.Id, false, "");
        }
        if (t.Origin == TicketOrigin.Agent && t.CreatedByAgentId == p.RecipientAgentId && t.ParentTicketId is { } parentId)
        {
            if (p.AssignmentEpoch != t.AssignmentEpoch)
                return new(null, true, "поздний ответ прежнего исполнителя");
            var parent = s.Tickets.Get(parentId);
            if (parent is null || parent.IsTerminal || parent.AssignedToAgentId != p.RecipientAgentId)
                return new(null, true, "родительская задача закрыта или передана");
            return new(parent.Id, false, "");
        }
        return new(null, true, "получатель больше не участник этого тикета");
    }

    public static string FormatInbound(IDataSession s, Guid recipientId, TicketMessage m)
    {
        var t = s.Tickets.Get(m.TicketId)!;
        var from = m.SenderKind switch
        {
            PartyKind.User => "пользователь",
            PartyKind.System => "система (служебное сообщение)",
            _ when m.SenderAgentId is { } id && t.CreatedByAgentId == id => "руководитель " + Name(s, id),
            _ when m.SenderAgentId is { } id => "подчинённый " + Name(s, id),
            _ => "?",
        };
        return $"[Входящее | от: {from} | тикет: {t.Id} \"{t.Title}\" | вид: {m.Kind}]\n{m.Body}";
    }

    private static string Name(IDataSession s, Guid id) => s.Teams.GetAgent(id)?.Name ?? "?";
}
