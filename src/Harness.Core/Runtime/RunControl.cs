using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Administrative actions of the user from the UI. All are audited as ByUser and re-checked here,
/// never trusted from disabled buttons. Arbitrary assignment across tree edges is not offered.
/// </summary>
public sealed class RunControl(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TicketWorkflow workflow,
    TicketControl control, Mailbox mail, Func<AppLimits> limits)
{
    public Ticket StartTask(Guid teamId, NewTicket brief) => store.Write(s =>
    {
        var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
        if (team.IsArchived)
            throw HarnessException.Invalid("Команда в архиве.");
        var root = s.Teams.GetAgent(team.RootAgentId)!;
        if (!root.IsEnabled)
            throw HarnessException.Invalid("Корневой сотрудник отключён.");
        return workflow.CreateRoot(s, team, brief, limits());
    });

    /// <summary>User reply or extra information to the root agent on its open root ticket.</summary>
    public void ReplyToRoot(Guid rootTicketId, string text) => store.Write(s =>
    {
        var t = RootTicket(s, rootTicketId);
        if (t.IsTerminal)
            throw HarnessException.Invalid("Поручение закрыто. Создайте новое.");
        if (string.IsNullOrWhiteSpace(text) || text.Length > 20000)
            throw HarnessException.Invalid("Сообщение пустое или слишком длинное.");
        return mail.ToAssignee(s, t, PartyKind.User, null, MessageKind.Answer, text);
    });

    public void AcceptRoot(Guid rootTicketId, string comment) => store.Write(s =>
    {
        workflow.Accept(s, RootTicket(s, rootTicketId), PartyKind.User, null, comment);
        return 0;
    });

    public void ReturnRoot(Guid rootTicketId, string comments) => store.Write(s =>
    {
        workflow.RequestChanges(s, RootTicket(s, rootTicketId), PartyKind.User, null, comments);
        return 0;
    });

    public void RequestTicketAction(Guid ticketId, TicketActionKind kind, string reason, Guid? newAgentId) => store.Write(s =>
    {
        var t = s.Tickets.Get(ticketId) ?? throw HarnessException.NotFound("Тикет");
        return control.Request(s, t, kind, reason, PartyKind.User, null, newAgentId, expectedVersion: null);
    });

    /// <summary>"Повторить": blocked ticket gets a new attempt; a terminal ticket gets a new linked ticket.</summary>
    public Guid Retry(Guid ticketId, bool acknowledgeUnknownSideEffects) => store.Write(s =>
    {
        var t = s.Tickets.Get(ticketId) ?? throw HarnessException.NotFound("Тикет");
        if (t.IsTerminal)
            return control.RetryTerminal(s, t, PartyKind.User, null, limits()).Id;
        if (t.Status != TicketStatus.Blocked)
            throw HarnessException.Invalid($"Повтор доступен для заблокированной задачи (сейчас {t.Status}).");
        if (s.Tickets.GetAction(t.Id) is not null)
            throw HarnessException.Conflict("Над тикетом выполняется другое действие.");
        var runs = s.Runs.ListByTicket(t.Id);
        if (runs.Any(r => r.PotentiallyActive))
            throw HarnessException.Busy("Остановка прежнего процесса не подтверждена. Проверьте его и подтвердите остановку.");
        if (runs.Any(r => !r.IsTerminal && r.Status != RunStatus.Paused))
            throw HarnessException.Busy("У задачи есть незавершённый запуск.");
        var unknown = runs.SelectMany(r => s.Tools.ListInvocations(null, r.Id, 100)).Count(i => i.State == ToolInvocationState.OutcomeUnknown);
        if (unknown > 0 && !acknowledgeUnknownSideEffects)
            throw HarnessException.Invalid($"Есть {unknown} действий с неизвестным исходом. Проверьте файлы и подтвердите, что повтор безопасен.");
        foreach (var paused in runs.Where(r => r.Status == RunStatus.Paused))
            lifecycle.SetStatus(s, paused, RunStatus.Cancelled, "Заменён повтором");
        var agent = s.Teams.GetAgent(t.AssignedToAgentId)!;
        var previous = runs.OrderBy(r => r.CreatedAt).LastOrDefault();
        workflow.Unblock(s, t, "Повтор по решению пользователя", "user");
        if (lifecycle.CreateRun(s, agent, t, previous?.Id, isRetry: true) is null)
            throw HarnessException.Invalid("Бюджет поручения исчерпан: увеличьте его.");
        log.Emit(s, EventScope.Of(t), EventTypes.AgentRecovered, $"Пользователь запустил повтор: {t.Title}", byUser: true);
        return t.Id;
    });

    public void Pause(PauseScopeKind kind, Guid scopeId) => store.Write(s =>
    {
        s.Runs.InsertPause(new PauseScope(Guid.NewGuid(), kind, scopeId, s.Now, true));
        return log.Emit(s, ScopeOf(s, kind, scopeId), EventTypes.RunStatusChanged, "Пользователь поставил паузу", byUser: true);
    });

    /// <summary>Paused attempts end as Cancelled (SupersededByResume); continuation is a new RunId.</summary>
    public void Resume(PauseScopeKind kind, Guid scopeId) => store.Write(s =>
    {
        foreach (var p in s.Runs.ListActivePauses().Where(p => p.Kind == kind && p.ScopeId == scopeId))
            s.Runs.DeactivatePause(p.Id);
        var stillPaused = PauseIndex.Load(s);
        foreach (var run in s.Runs.ListNonTerminal().Where(r => r.Status == RunStatus.Paused && !stillPaused.Covers(s, r)))
        {
            var ticket = s.Tickets.Get(run.TicketId)!;
            lifecycle.SetStatus(s, run, RunStatus.Cancelled, "SupersededByResume");
            if (!ticket.IsTerminal && ticket.AssignmentEpoch == run.AssignmentEpoch && ticket.Status != TicketStatus.Blocked)
                lifecycle.CreateRun(s, s.Teams.GetAgent(run.AgentId)!, ticket, run.Id, isRetry: false);
        }
        return log.Emit(s, ScopeOf(s, kind, scopeId), EventTypes.AgentRecovered, "Пользователь продолжил работу", byUser: true);
    });

    /// <summary>The user checked that a potentially active process is gone (audited manual confirmation).</summary>
    public void ConfirmStopped(Guid runId) => store.Write(s =>
    {
        var run = s.Runs.Get(runId) ?? throw HarnessException.NotFound("Запуск");
        run.PotentiallyActive = false;
        s.Runs.Update(run);
        return log.Emit(s, EventScope.Of(run), EventTypes.ProcessExited, "Пользователь подтвердил остановку процесса", EventSeverity.Warning, byUser: true);
    });

    public void RaiseBudget(Guid rootTicketId, int extraRuns, int extraTickets, int extraRetries, int extraMinutes) => store.Write(s =>
    {
        if (extraRuns < 0 || extraTickets < 0 || extraRetries < 0 || extraMinutes < 0)
            throw HarnessException.Invalid("Бюджет можно только увеличить.");
        var b = s.Tickets.GetBudget(rootTicketId) ?? throw HarnessException.NotFound("Бюджет");
        b.MaxRuns += extraRuns;
        b.MaxTickets += extraTickets;
        b.MaxRetries += extraRetries;
        b.Deadline = (b.Deadline is { } d && d > s.Now ? d : s.Now).AddMinutes(extraMinutes);
        s.Tickets.UpdateBudget(b);
        var root = s.Tickets.Get(rootTicketId)!;
        return log.Emit(s, EventScope.Of(root), EventTypes.BudgetExhausted, "Пользователь увеличил бюджет поручения", byUser: true,
            details: new { extraRuns, extraTickets, extraRetries, extraMinutes });
    });

    private static Ticket RootTicket(IDataSession s, Guid id)
    {
        var t = s.Tickets.Get(id) ?? throw HarnessException.NotFound("Поручение");
        return t.Origin == TicketOrigin.User ? t : throw HarnessException.Denied("Пользователь общается только с корневым агентом.");
    }

    private static EventScope ScopeOf(IDataSession s, PauseScopeKind kind, Guid id) =>
        kind == PauseScopeKind.Team ? new EventScope(id) : s.Tickets.Get(id) is { } t ? EventScope.Of(t) : new EventScope(TicketId: id);
}
