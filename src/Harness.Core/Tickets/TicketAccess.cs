using Harness.Core.Model;

namespace Harness.Core.Tickets;

/// <summary>Role of an agent towards one ticket. Kinship or a known Id gives no role (spec 04 ticket access).</summary>
public enum TicketRole { None, Creator, Assignee }

/// <summary>Pure access matrix. Previous assignees, ancestors, siblings and other branches get None.</summary>
public static class TicketAccess
{
    public static TicketRole RoleOf(Guid agentId, Ticket ticket)
    {
        if (ticket.AssignedToAgentId == agentId)
            return TicketRole.Assignee;
        if (ticket.Origin == TicketOrigin.Agent && ticket.CreatedByAgentId == agentId)
            return TicketRole.Creator;
        return TicketRole.None;
    }

    /// <summary>Messages an agent may see in its role: only its own edge and, for the assignee, only the current epoch.</summary>
    public static bool CanSeeMessage(Guid agentId, Ticket ticket, TicketMessage m)
    {
        var role = RoleOf(agentId, ticket);
        var addressedOrSent = m.RecipientAgentId == agentId || m.SenderAgentId == agentId;
        return role switch
        {
            TicketRole.Assignee => addressedOrSent && m.AssignmentEpoch == ticket.AssignmentEpoch,
            TicketRole.Creator => addressedOrSent,
            _ => false,
        };
    }

    public static bool IsDirectReport(Agent manager, Agent candidate) =>
        candidate.ParentId == manager.Id && candidate.TeamId == manager.TeamId && !candidate.IsArchived;
}
