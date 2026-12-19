using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Turns ready inbox entries into work: wakes a Waiting run of the same assignment or creates a new
/// Queued attempt. Stale entries are dropped; paused, disabled and blocked work keeps its entries.
/// </summary>
public sealed class InboxDispatcher(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TicketWorkflow workflow, Mailbox mail)
{
    public IReadOnlySet<Guid> Dispatch() => store.Write(s =>
    {
        var wake = new HashSet<Guid>();
        var pauses = PauseIndex.Load(s);
        foreach (var p in s.Messages.ListReady(s.Now, 500))
        {
            var target = Routing.ContextTicketFor(s, p);
            if (target.Drop)
            {
                s.Messages.SetPendingState(p.Id, DeliveryState.Dropped);
                log.Emit(s, new(null, p.RecipientAgentId, p.TicketId), EventTypes.CommandRejected,
                    "Устаревшее сообщение не доставлено: " + target.Reason, detail: EventDetail.Diagnostic);
                continue;
            }
            var ticket = s.Tickets.Get(target.TicketId!.Value)!;
            var agent = s.Teams.GetAgent(p.RecipientAgentId)!;
            if (!agent.IsEnabled || agent.IsArchived || ticket.Status is TicketStatus.Blocked or TicketStatus.Review
                || pauses.CoversTicket(s, ticket.Id) || s.Tickets.GetAction(ticket.Id) is not null)
                continue;

            var runs = s.Runs.ListByTicket(ticket.Id)
                .Where(r => !r.IsTerminal && r.AgentId == agent.Id && r.AssignmentEpoch == ticket.AssignmentEpoch).ToList();
            if (runs.FirstOrDefault(r => r.Status == RunStatus.Waiting) is { } waiting)
                wake.Add(waiting.Id);
            else if (runs.Count == 0 && lifecycle.CreateRun(s, agent, ticket, previousRunId: null, isRetry: false) is null)
                BlockForBudget(s, ticket);
        }
        return (IReadOnlySet<Guid>)wake;
    });

    private void BlockForBudget(IDataSession s, Ticket ticket)
    {
        workflow.Block(s, ticket, "Бюджет поручения исчерпан");
        var root = s.Tickets.Get(ticket.RootTicketId)!;
        mail.ToCreator(s, root, PartyKind.System, null, MessageKind.Info,
            $"Бюджет поручения \"{root.Title}\" исчерпан: работа остановлена. Увеличьте бюджет или отмените поручение.");
    }
}
