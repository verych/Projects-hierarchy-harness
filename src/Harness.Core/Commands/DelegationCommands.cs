using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Commands;

/// <summary>Operations of a manager towards tickets it created for its direct reports.</summary>
internal sealed class DelegationCommands(TicketWorkflow workflow, TicketControl control, Mailbox mail, Func<AppLimits> limits)
{
    public object ListDirectReports(IDataSession s, RunContext ctx, Payload p)
    {
        p.NoOtherFields();
        return new { directReports = TicketViews.DirectReports(s, ctx.Agent) };
    }

    public object CreateChildTicket(IDataSession s, RunContext ctx, Ticket runTicket, Payload p)
    {
        var assigneeId = p.Id("assigneeAgentId");
        var brief = new NewTicket(p.Str("title", 300), p.Str("description"), p.OptStr("acceptanceCriteria", 10000) ?? "",
            p.OptPriority("priority"), p.OptStr("deadline", 200));
        var deps = p.Ids("dependsOnTicketIds");
        p.NoOtherFields();
        var assignee = s.Teams.GetAgent(assigneeId);
        if (assignee is null || !TicketAccess.IsDirectReport(ctx.Agent, assignee))
            throw HarnessException.Denied("Поручение можно дать только своему непосредственному подчинённому (см. ListDirectReports).");
        var t = workflow.CreateChild(s, runTicket, ctx.Agent, assignee, brief, deps);
        return new { created = true, ticketId = t.Id, assigneeAgentId = assignee.Id, assignee = assignee.Name, status = t.Status.ToString() };
    }

    public object SendChildMessage(IDataSession s, RunContext ctx, Payload p)
    {
        var t = OwnChildTicket(s, ctx, p, x => x.Status != TicketStatus.Review);
        var text = p.Str("text", 8000);
        p.NoOtherFields();
        if (t.IsTerminal)
            throw HarnessException.Invalid("Тикет уже закрыт.");
        // A ticket in Review has no running assignee: a plain message would wait forever and so would the manager.
        if (t.Status == TicketStatus.Review)
            throw HarnessException.Invalid("Тикет сдан и ждёт твоей проверки: исполнитель сейчас не работает и сообщение не прочитает. " +
                "Вопросы и замечания передай через RequestChanges {\"ticketId\",\"comments\"} (тикет вернётся исполнителю), или прими результат AcceptResult.");
        var m = mail.ToAssignee(s, t, PartyKind.Agent, ctx.Agent.Id, MessageKind.Answer, text);
        return new { sent = true, messageId = m.Id };
    }

    /// <summary>
    /// Accepting is a check, not a formality: with acceptance criteria on the ticket the manager states for each point
    /// whether it is met (criteriaCheck). The check goes to the assignee with the acceptance.
    /// </summary>
    public object AcceptResult(IDataSession s, RunContext ctx, Payload p, bool requireCheck = false)
    {
        var t = OwnChildTicket(s, ctx, p, x => x.Status == TicketStatus.Review);
        var comment = p.OptStr("comment", 4000) ?? "";
        var check = p.OptStr("criteriaCheck", 8000);
        p.NoOtherFields();
        if (t.Status == TicketStatus.Done)
            return new { accepted = true, ticketId = t.Id, note = "Уже принят раньше: ничего не изменилось." };
        if (requireCheck && !string.IsNullOrWhiteSpace(t.AcceptanceCriteria) && string.IsNullOrWhiteSpace(check))
            throw HarnessException.Invalid("Прежде чем принять, проверь результат по каждому критерию готовности тикета и передай проверку " +
                "в поле criteriaCheck: по каждому пункту - выполнен или нет и почему. Критерии: " + t.AcceptanceCriteria +
                " Если какой-то пункт не выполнен, верни работу через RequestChanges.");
        if (!string.IsNullOrWhiteSpace(check))
            comment = (comment + "\n\nПроверка по критериям:\n" + check).Trim();
        workflow.Accept(s, t, PartyKind.Agent, ctx.Agent.Id, comment);
        return new { accepted = true, ticketId = t.Id };
    }

    public object RequestChanges(IDataSession s, RunContext ctx, Payload p)
    {
        var t = OwnChildTicket(s, ctx, p, x => x.Status == TicketStatus.Review);
        var comments = p.Str("comments", 8000);
        p.NoOtherFields();
        workflow.RequestChanges(s, t, PartyKind.Agent, ctx.Agent.Id, comments);
        return new { returned = true, ticketId = t.Id };
    }

    /// <summary>Blocked after a failure: same assignee tries again. Terminal: a new linked ticket.</summary>
    public object RequestRetry(IDataSession s, RunContext ctx, Payload p)
    {
        var t = OwnChildTicket(s, ctx, p);
        p.NoOtherFields();
        if (t.IsTerminal)
        {
            var retry = control.RetryTerminal(s, t, PartyKind.Agent, ctx.Agent.Id, limits());
            return new { retried = true, newTicketId = retry.Id };
        }
        // Already moving again (a dependency done earlier in the same answer unblocked it): the retry has nothing to do.
        if (t.Status is TicketStatus.Assigned or TicketStatus.InProgress)
            return new { retried = false, ticketId = t.Id, status = t.Status.ToString(), note = "Тикет уже снова в работе: повтор не нужен." };
        if (t.Status != TicketStatus.Blocked)
            throw HarnessException.Invalid($"Повтор доступен для заблокированного тикета (сейчас {t.Status}).");
        if (s.Tickets.GetAction(t.Id) is not null)
            throw HarnessException.Conflict("Над тикетом выполняется другое действие.");
        if (s.Runs.ListByTicket(t.Id).Any(r => r.PotentiallyActive))
            throw HarnessException.Busy("Остановка прежнего процесса не подтверждена: повтор запрещён до проверки.");
        workflow.Unblock(s, t, "Постановщик запросил повтор", "agent");
        mail.ToAssignee(s, t, PartyKind.Agent, ctx.Agent.Id, MessageKind.Info,
            "Постановщик просит повторить попытку. Проверьте, что уже сделано, прежде чем повторять действия.");
        return new { retried = true, ticketId = t.Id };
    }

    public object TicketAction(IDataSession s, RunContext ctx, Payload p, TicketActionKind kind, long? expectedVersion)
    {
        var t = OwnChildTicket(s, ctx, p);
        var newAgent = kind == TicketActionKind.Reassign ? p.Id("newAssigneeAgentId") : (Guid?)null;
        var reason = p.Str("reason", 2000);
        p.NoOtherFields();
        control.Request(s, t, kind, reason, PartyKind.Agent, ctx.Agent.Id, newAgent, expectedVersion);
        return new { requested = kind.ToString(), ticketId = t.Id, note = "Действие завершится после подтверждённой остановки работы." };
    }

    /// <summary>
    /// The sub-ticket the command is about. Without ticketId a non-destructive command (fits given) takes the only open
    /// sub-ticket it can apply to, e.g. the one result waiting for review; otherwise the open sub-tickets are listed.
    /// </summary>
    private static Ticket OwnChildTicket(IDataSession s, RunContext ctx, Payload p, Func<Ticket, bool>? fits = null)
    {
        if (p.OptStr("ticketId", 64) is null)
        {
            if (fits is not null && s.Tickets.ListChildren(ctx.Run.TicketId).Where(t => !t.IsTerminal && fits(t)).ToList() is [var only])
                return only;
            var open = s.Tickets.ListChildren(ctx.Run.TicketId).Where(t => !t.IsTerminal).Select(t => $"{t.Id} \"{t.Title}\"").ToList();
            throw HarnessException.Invalid("Поле ticketId обязательно: укажи тикет подчинённого. " +
                (open.Count == 0 ? "Открытых поручений в текущей задаче нет." : "Открытые поручения текущей задачи: " + string.Join("; ", open) + "."));
        }
        var t = s.Tickets.Get(p.Id("ticketId"));
        if (t is null || t.Origin != TicketOrigin.Agent || t.CreatedByAgentId != ctx.Agent.Id)
            throw HarnessException.Denied("Это действие доступно только для тикетов, которые вы поставили своим подчинённым.");
        // A run acts only inside its own task: sub-tickets of another task of the same manager are not touched from here.
        if (t.ParentTicketId != ctx.Run.TicketId)
            throw HarnessException.Denied($"Тикет {t.Id} относится к другой твоей задаче, не к текущей ({ctx.Run.TicketId}). Действуй только с подзадачами текущей задачи.");
        return t;
    }
}
