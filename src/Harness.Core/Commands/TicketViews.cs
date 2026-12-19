using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Commands;

/// <summary>Role-filtered views returned to models. Fields not listed here never reach another agent.</summary>
internal static class TicketViews
{
    public static object ForAgent(IDataSession s, Guid agentId, Ticket t)
    {
        var role = TicketAccess.RoleOf(agentId, t);
        if (role == TicketRole.None)
            throw HarnessException.Denied("Нет доступа к этому тикету.");
        var messages = s.Messages.ListByTicket(t.Id)
            .Where(m => TicketAccess.CanSeeMessage(agentId, t, m))
            .TakeLast(30)
            .Select(m => new
            {
                from = m.SenderAgentId == agentId ? "me" : m.SenderKind.ToString().ToLowerInvariant(),
                kind = m.Kind.ToString(),
                text = m.Body,
                at = m.CreatedAt,
            }).ToList();
        var assignee = s.Teams.GetAgent(t.AssignedToAgentId);
        return new
        {
            ticketId = t.Id,
            myRole = role.ToString(),
            title = t.Title,
            description = t.Description,
            acceptanceCriteria = t.AcceptanceCriteria,
            status = t.Status.ToString(),
            version = t.Version,
            blockReason = t.BlockReason,
            assignee = role == TicketRole.Creator ? assignee?.Name : "me",
            result = role == TicketRole.Creator && t.Status is TicketStatus.Review or TicketStatus.Done ? t.ResultText : null,
            // The assignee sees its own sub-tickets; the creator does not see grandchildren.
            myChildTickets = role == TicketRole.Assignee
                ? s.Tickets.ListChildren(t.Id).Select(c => new { ticketId = c.Id, c.Title, status = c.Status.ToString() }).ToList()
                : null,
            artifacts = s.Tools.ListGrantedTo(agentId).Where(a => a.TicketId == t.Id || IsChildOf(s, a.TicketId, t.Id))
                .Select(a => new { artifactId = a.Id, a.Name, a.Version }).ToList(),
            messages,
        };
    }

    public static object DirectReports(IDataSession s, Agent manager)
    {
        var mine = s.Tickets.ListCreatedBy(manager.Id).Where(t => !t.IsTerminal).ToList();
        return s.Teams.ListAgents(manager.TeamId, false)
            .Where(a => TicketAccess.IsDirectReport(manager, a))
            .Select(a => new
            {
                agentId = a.Id,
                name = a.Name,
                role = a.Role,
                specialization = a.RoleDescription,
                enabled = a.IsEnabled,
                openTicketsFromMe = mine.Count(t => t.AssignedToAgentId == a.Id),
            }).ToList();
    }

    private static bool IsChildOf(IDataSession s, Guid ticketId, Guid parentId) =>
        s.Tickets.Get(ticketId)?.ParentTicketId == parentId;
}
