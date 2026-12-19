using System.Text.Json;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Second phase of Cancel/Fail/Reassign (spec 05 reassignment contract). Requests stop of every run
/// in the affected ticket subtree and completes the action only when all of them are confirmed stopped.
/// A potentially active process keeps the ticket Blocked: it is a reason, not a permission.
/// </summary>
public sealed class TicketActionExecutor(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TicketWorkflow workflow,
    Mailbox mail, Func<IDataSession, IReadOnlyCollection<Guid>, string?>? releaseWorkspaces = null)
{
    public void ProcessAll()
    {
        var pending = store.Read(s => s.Tickets.ListActions());
        foreach (var action in pending)
            store.Write(s => Process(s, action));
    }

    private bool Process(IDataSession s, PendingTicketAction action)
    {
        var ticket = s.Tickets.Get(action.TicketId)!;
        var subtree = TicketControl.OpenSubtree(s, ticket);
        var ids = subtree.Select(t => t.Id).ToHashSet();
        var runs = ids.SelectMany(id => s.Runs.ListByTicket(id)).ToList();
        foreach (var run in runs.Where(r => !r.IsTerminal))
        {
            if (run.HoldsSlot)
                lifecycle.SetStatus(s, run, RunStatus.Cancelling, $"{action.Action} тикета");
            else if (run.Status is RunStatus.Queued or RunStatus.Waiting or RunStatus.Paused or RunStatus.RetryPending)
                lifecycle.SetStatus(s, run, RunStatus.Cancelled, $"{action.Action} тикета");
        }
        if (runs.Any(r => !r.IsTerminal || r.PotentiallyActive))
            return false;
        // Writable directories of the old work must be released first; the UI shows the pending action meanwhile.
        if (releaseWorkspaces?.Invoke(s, ids) is not null)
            return false;

        if (action.Action == TicketActionKind.Reassign)
            CompleteReassign(s, ticket, action);
        else
            CompleteClose(s, ticket, action);
        s.Tickets.DeleteAction(ticket.Id);
        return true;
    }

    private void CompleteClose(IDataSession s, Ticket ticket, PendingTicketAction action)
    {
        var terminal = action.Action == TicketActionKind.Cancel ? TicketStatus.Cancelled : TicketStatus.Failed;
        workflow.Close(s, ticket, terminal, action.Reason, action.Initiator);
        if (ticket.Origin == TicketOrigin.Agent && action.Initiator != "agent")
            mail.ToCreator(s, ticket, PartyKind.System, null, MessageKind.Info,
                $"Пользователь закрыл тикет \"{ticket.Title}\" как {terminal}: {action.Reason}");
        else if (ticket.Origin == TicketOrigin.Agent)
            mail.ToCreator(s, ticket, PartyKind.System, null, MessageKind.Info,
                $"Тикет \"{ticket.Title}\" закрыт как {terminal} после остановки работы.");
    }

    private void CompleteReassign(IDataSession s, Ticket ticket, PendingTicketAction action)
    {
        if (ticket.Version != action.ExpectedVersion + 1)
        {
            workflow.Block(s, ticket, "Переназначение отменено: тикет изменился во время операции");
            log.Emit(s, EventScope.Of(ticket), EventTypes.TicketReassigned, "Переназначение отклонено: конфликт версии", EventSeverity.Warning);
            return;
        }
        Agent candidate;
        try
        {
            candidate = TicketControl.PrecheckCandidate(s, ticket, action.NewAgentId);
        }
        catch (HarnessException ex)
        {
            workflow.Block(s, ticket, "Переназначение невозможно: " + ex.Message);
            return;
        }

        // Previous unfinished sub-tickets are cancelled: the new assignee never manages someone else's reports.
        foreach (var child in s.Tickets.ListChildren(ticket.Id).Where(c => !c.IsTerminal))
            workflow.Close(s, child, TicketStatus.Cancelled, "Отменён при переназначении родительской задачи", "system");

        var oldAgentId = ticket.AssignedToAgentId;
        var handoff = BuildHandoff(s, ticket);
        workflow.SetStatus(s, ticket, TicketStatus.Assigned, "Переназначение", action.Initiator, () =>
        {
            ticket.AssignedToAgentId = candidate.Id;
            ticket.AssignmentEpoch++;
            ticket.BlockReason = null;
            ticket.ResumeStatus = null;
        });
        s.Tickets.InsertAssignment(new TicketAssignment(ticket.Id, ticket.AssignmentEpoch, oldAgentId, candidate.Id, action.Reason,
            action.Initiator, JsonSerializer.Serialize(handoff), s.Now));
        GrantHandoffArtifacts(s, ticket, candidate.Id);
        lifecycle.CreateRun(s, candidate, ticket, previousRunId: null, isRetry: false);
        mail.ToAssignee(s, ticket, PartyKind.System, null, MessageKind.Handoff,
            TicketWorkflow.Brief(ticket) + "\n\nПередача (handoff):\n" + JsonSerializer.Serialize(handoff, new JsonSerializerOptions { WriteIndented = true }));
        log.Emit(s, EventScope.Of(ticket), EventTypes.TicketReassigned,
            $"{ticket.Title}: переназначено {s.Teams.GetAgent(oldAgentId)?.Name} -> {candidate.Name}",
            details: new { oldAgentId, newAgentId = candidate.Id, epoch = ticket.AssignmentEpoch, reason = action.Reason },
            byUser: action.Initiator == "user");
    }

    /// <summary>Official information only: brief, criteria, reports, confirmed artifacts, open questions. Never private history.</summary>
    private static object BuildHandoff(IDataSession s, Ticket t)
    {
        var messages = s.Messages.ListByTicket(t.Id).Where(m => m.AssignmentEpoch == t.AssignmentEpoch).ToList();
        return new
        {
            goal = t.Title,
            acceptanceCriteria = t.AcceptanceCriteria,
            officialReports = messages.Where(m => m.Kind == MessageKind.Report).Select(m => m.Body).ToList(),
            confirmedResult = t.ResultText,
            artifacts = s.Tools.ListArtifactsByTicket(t.Id).Where(a => s.Tools.HasGrant(a.Id, t.CreatedByAgentId ?? Guid.Empty))
                .Select(a => new { a.Id, a.Name, a.Version, a.Sha256 }).ToList(),
            openQuestions = messages.Where(m => m.Kind == MessageKind.Question).Select(m => m.Body).ToList(),
            note = "Прежний исполнитель мог частично изменить файлы проекта; проверьте состояние перед повтором действий.",
        };
    }

    private static void GrantHandoffArtifacts(IDataSession s, Ticket t, Guid newAgentId)
    {
        foreach (var a in s.Tools.ListArtifactsByTicket(t.Id).Where(a => s.Tools.HasGrant(a.Id, t.CreatedByAgentId ?? Guid.Empty)))
            s.Tools.InsertGrant(new ArtifactGrant(a.Id, newAgentId, t.Id, "handoff", t.CreatedByAgentId!.Value, s.Now));
    }
}
