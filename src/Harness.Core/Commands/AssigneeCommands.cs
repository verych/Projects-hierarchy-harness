using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Commands;

/// <summary>Operations of the current assignee towards its own ticket and its direct manager.</summary>
internal sealed class AssigneeCommands(TicketWorkflow workflow, Mailbox mail)
{
    public object ReadTicket(IDataSession s, RunContext ctx, Payload p)
    {
        var id = p.Id("ticketId");
        p.NoOtherFields();
        var t = s.Tickets.Get(id);
        // Same answer for "does not exist" and "not yours": guessing an Id reveals nothing.
        if (t is null || t.TeamId != ctx.Agent.TeamId || TicketAccess.RoleOf(ctx.Agent.Id, t) == TicketRole.None)
            throw HarnessException.Denied("Нет доступа к этому тикету.");
        return TicketViews.ForAgent(s, ctx.Agent.Id, t);
    }

    public object SendParentMessage(IDataSession s, RunContext ctx, Ticket runTicket, Payload p)
    {
        var kind = p.Enum("kind", "Question", "Progress", "Escalation");
        var text = p.Str("text", 8000);
        p.NoOtherFields();
        var messageKind = kind == "Progress" ? MessageKind.Progress : MessageKind.Question;
        var body = kind == "Escalation" ? "[Эскалация] " + text : text;
        var m = mail.ToCreator(s, runTicket, PartyKind.Agent, ctx.Agent.Id, messageKind, body, wake: kind != "Progress");
        return new { sent = true, messageId = m.Id, to = runTicket.Origin == TicketOrigin.User ? "user" : "manager" };
    }

    public object SubmitReport(IDataSession s, RunContext ctx, Ticket runTicket, Payload p, bool requireInstructions = false)
    {
        // A report carries the whole result: a smaller cap only made assignees squeeze their work to fit it.
        var result = p.Str("result", Context.AgentCards.MaxReportChars);
        var waived = p.Ids("waivedChildTicketIds");
        var check = p.OptStr("instructionsCheck", 8000);
        p.NoOtherFields();
        // The last step is where long personal instructions get forgotten (a final format, a rebuilt file): the assignee
        // goes through them against the final result before handing it in.
        if (requireInstructions && !string.IsNullOrWhiteSpace(ctx.Agent.Instructions) && string.IsNullOrWhiteSpace(check))
            throw HarnessException.Invalid("У тебя есть личные инструкции: прежде чем сдать, пройди по их требованиям к результату и в поле " +
                "instructionsCheck отметь по каждому, выполнено ли оно в итоговом результате (формат и вид, файлы, проверки). " +
                "Что не выполнено - доделай до сдачи.");
        if (!string.IsNullOrWhiteSpace(check) && runTicket.Origin != TicketOrigin.User)
            mail.ToCreator(s, runTicket, PartyKind.Agent, ctx.Agent.Id, MessageKind.Progress,
                "Сверка результата с моими личными инструкциями:\n" + check, wake: false);
        workflow.SubmitReport(s, runTicket, ctx.Agent, result, waived.ToHashSet());
        return new { submitted = true, ticketId = runTicket.Id, status = runTicket.Status.ToString() };
    }

    /// <summary>
    /// SetPlan: the assignee's plan for its ticket - what it does itself, what and to whom it delegates, which of its
    /// tools it uses and why a team member is not used. Goes to the manager (or the user) as Progress, wakes nobody.
    /// </summary>
    public object SetPlan(IDataSession s, RunContext ctx, Ticket runTicket, Payload p, bool requireInstructions = false)
    {
        // The plan is about the current ticket: an extra ticketId of it or the field name "plan" are taken as meant.
        var text = p.OptStr("text", 8000) ?? p.OptStr("plan", 8000) ?? throw HarnessException.Invalid("Поле text обязательно: опиши план словами.");
        var fromInstructions = p.OptStr("instructions", 8000);
        if (p.OptId("ticketId") is { } tid && tid != runTicket.Id)
            throw HarnessException.Invalid("SetPlan относится к твоей текущей задаче: ticketId другой задачи здесь не нужен.");
        p.NoOtherFields();
        // Long personal instructions get lost next to the task: naming what applies here keeps them in the work.
        if (requireInstructions && !string.IsNullOrWhiteSpace(ctx.Agent.Instructions) && string.IsNullOrWhiteSpace(fromInstructions))
            throw HarnessException.Invalid("У тебя есть личные инструкции: в поле instructions перечисли по пунктам их требования, которые относятся " +
                "к этой задаче (формат и вид результата, файлы, проверки, стиль), и как ты их выполнишь. Они входят в план.");
        if (!string.IsNullOrWhiteSpace(fromInstructions))
            text += "\n\nТребования моих инструкций к этой задаче:\n" + fromInstructions;
        var m = mail.ToCreator(s, runTicket, PartyKind.Agent, ctx.Agent.Id, MessageKind.Progress, PlanPrefix + text, wake: false);
        var team = s.Teams.ListAgents(ctx.Agent.TeamId, false).Where(a => a.ParentId == ctx.Agent.Id && a.IsEnabled).ToList();
        return new
        {
            planned = true, messageId = m.Id,
            // Facts next to the plan: a plan built on a stale belief ("у него нет веба") is corrected before anything is done.
            teamFacts = workflow.Cards is { } cards ? team.Select(a => $"{a.Name} ({a.Role}): {cards.Card(s, a)}").ToList() : null,
            next = team.Count == 0 ? null
                : "Сверь план с фактами о команде (teamFacts): они важнее твоей истории и чужих слов. Если план с ними расходится, исправь его новым SetPlan.",
        };
    }

    public const string PlanPrefix = "[План] ";

    /// <summary>Assignments (ticket and epoch) whose report already got the reminder about direct reports left without work.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Guid, long), bool> Reminded = new();

    /// <summary>
    /// A plan can fall apart after a failure or a restart of the work: the first report of an assignment is held once when
    /// some direct reports got nothing in it, so a reviewer promised in the plan is not forgotten. A second report goes through.
    /// </summary>
    internal static void RemindUnusedReports(IDataSession s, RunContext ctx, Ticket runTicket)
    {
        var reports = s.Teams.ListAgents(ctx.Agent.TeamId, false).Where(a => a.ParentId == ctx.Agent.Id && a.IsEnabled).ToList();
        if (reports.Count == 0)
            return;
        var used = s.Tickets.ListChildren(runTicket.Id).Select(t => t.AssignedToAgentId).ToHashSet();
        var idle = reports.Where(r => !used.Contains(r.Id)).Select(r => r.Name).ToList();
        if (idle.Count > 0 && Reminded.TryAdd((runTicket.Id, runTicket.AssignmentEpoch), true))
            throw HarnessException.Invalid($"Отчёт не принят один раз для сверки с планом: в этой задаче ты ничего не поручил ({string.Join(", ", idle)}). " +
                "Если по плану они должны были участвовать (например, проверить результат), поручи им сейчас. Если не нужны - повтори SubmitReport, он пройдёт.");
    }

    /// <summary>An assignee with direct reports decides on its team before delegating or reporting.</summary>
    internal static void RequirePlan(IDataSession s, RunContext ctx, Ticket runTicket)
    {
        var reports = s.Teams.ListAgents(ctx.Agent.TeamId, false).Where(a => a.ParentId == ctx.Agent.Id && a.IsEnabled).ToList();
        if (reports.Count == 0)
            return;
        var planned = s.Messages.ListByTicket(runTicket.Id).Any(m => m.SenderAgentId == ctx.Agent.Id && m.Kind == MessageKind.Progress
            && m.AssignmentEpoch == runTicket.AssignmentEpoch && m.Body.StartsWith(PlanPrefix, StringComparison.Ordinal));
        if (!planned)
            throw HarnessException.Invalid("Сначала зафиксируй план командой SetPlan {\"text\"}: что делаешь сам, что и кому поручаешь из команды (" +
                string.Join(", ", reports.Select(r => r.Name)) + "), какие свои инструменты используешь; кого не задействуешь - почему.");
    }

    public object SetBlocked(IDataSession s, RunContext ctx, Ticket runTicket, Payload p)
    {
        var ticketId = p.OptId("ticketId") ?? runTicket.Id;
        var reason = p.Str("reason", 2000);
        p.NoOtherFields();
        var t = s.Tickets.Get(ticketId);
        if (t is null || TicketAccess.RoleOf(ctx.Agent.Id, t) == TicketRole.None)
            throw HarnessException.Denied("Нет доступа к этому тикету.");
        if (t.IsTerminal)
            throw HarnessException.Invalid("Тикет уже закрыт.");
        // A blocked ticket gets no messages: an assignee that blocks its own task to "wait" never hears the answer it waits for.
        if (t.AssignedToAgentId == ctx.Agent.Id)
            throw HarnessException.Invalid("Свою задачу на ожидание не ставь: заблокированная задача не получает сообщений. Чтобы ждать, " +
                "заверши ход ({\"commands\":[]}) - тебя разбудит ответ руководителя или отчёт подчинённого; вопрос руководителю - SendParentMessage.");
        workflow.Block(s, t, "Участник: " + reason, "agent");
        if (t.Id != runTicket.Id)
            mail.ToAssignee(s, t, PartyKind.Agent, ctx.Agent.Id, MessageKind.Info, "Постановщик поставил задачу на ожидание: " + reason, wake: false);
        return new { blocked = true, ticketId = t.Id };
    }
}
