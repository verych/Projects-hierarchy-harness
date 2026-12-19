using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tickets;

/// <summary>
/// Stores an addressed message along one edge and, for agent recipients, its durable inbox entry,
/// in the caller's transaction. The only way messages between parties are created.
/// </summary>
public sealed class Mailbox(RuntimeLog log)
{
    public TicketMessage ToAssignee(IDataSession s, Ticket t, PartyKind senderKind, Guid? senderAgentId, MessageKind kind,
        string body, bool wake = true) =>
        Send(s, t, senderKind, senderAgentId, PartyKind.Agent, t.AssignedToAgentId, kind, body, wake);

    /// <summary>To the creator of the ticket: the parent agent, or the user for the root ticket.</summary>
    public TicketMessage ToCreator(IDataSession s, Ticket t, PartyKind senderKind, Guid? senderAgentId, MessageKind kind,
        string body, bool wake = true) =>
        t.Origin == TicketOrigin.User
            ? Send(s, t, senderKind, senderAgentId, PartyKind.User, null, kind, body, wake: false)
            : Send(s, t, senderKind, senderAgentId, PartyKind.Agent, t.CreatedByAgentId, kind, body, wake);

    private TicketMessage Send(IDataSession s, Ticket t, PartyKind senderKind, Guid? senderAgentId,
        PartyKind recipientKind, Guid? recipientAgentId, MessageKind kind, string body, bool wake)
    {
        var message = new TicketMessage
        {
            Id = Guid.NewGuid(), TeamId = t.TeamId, TicketId = t.Id, AssignmentEpoch = t.AssignmentEpoch,
            SenderKind = senderKind, SenderAgentId = senderAgentId, RecipientKind = recipientKind,
            RecipientAgentId = recipientAgentId, Kind = kind, Body = body, CreatedAt = s.Now,
        };
        s.Messages.Insert(message);
        if (wake && recipientKind == PartyKind.Agent && recipientAgentId is { } to)
        {
            s.Messages.InsertPending(new PendingMessage
            {
                Id = Guid.NewGuid(), RecipientAgentId = to, TicketId = t.Id, AssignmentEpoch = t.AssignmentEpoch,
                MessageId = message.Id, State = DeliveryState.Pending, NextAttemptAt = s.Now, CreatedAt = s.Now,
            });
        }

        var toParent = recipientKind == PartyKind.User || (recipientAgentId is not null && recipientAgentId == t.CreatedByAgentId);
        var type = senderKind == PartyKind.System ? EventTypes.FailureRecorded
            : kind == MessageKind.Report ? EventTypes.ReportSubmitted
            : toParent ? EventTypes.ParentMessageSent : EventTypes.ChildMessageSent;
        if (senderKind != PartyKind.System || kind == MessageKind.Failure)
        {
            log.Emit(s, new(t.TeamId, senderAgentId ?? recipientAgentId, t.Id), type,
                $"{Who(s, senderKind, senderAgentId)} -> {Who(s, recipientKind, recipientAgentId)}: {kind}",
                severity: kind == MessageKind.Failure ? EventSeverity.Warning : EventSeverity.Info,
                detail: kind is MessageKind.Progress or MessageKind.Info ? EventDetail.Detailed : EventDetail.Brief,
                details: new { messageId = message.Id, kind = kind.ToString() }, byUser: senderKind == PartyKind.User);
        }
        return message;
    }

    private static string Who(IDataSession s, PartyKind kind, Guid? agentId) => kind switch
    {
        PartyKind.User => "Пользователь",
        PartyKind.System => "Система",
        _ => agentId is { } id ? s.Teams.GetAgent(id)?.Name ?? "?" : "?",
    };
}
