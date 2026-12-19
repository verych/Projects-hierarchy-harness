using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Applies durable control state to runs each scheduler pass: pause scopes, disabled agents,
/// confirmed stops of absent processes and due automatic retries.
/// </summary>
public sealed class ControlSweep(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TicketWorkflow workflow)
{
    public void Sweep(IReadOnlySet<Guid> activeRunIds, Action<Guid> cancelActive)
    {
        var toCancel = store.Write(s =>
        {
            var pauses = PauseIndex.Load(s);
            var cancel = new List<Guid>();
            foreach (var run in s.Runs.ListNonTerminal())
            {
                var agent = s.Teams.GetAgent(run.AgentId);
                var disabled = agent is null || !agent.IsEnabled || agent.IsArchived;
                if (disabled)
                    StopRun(s, run, RunStatus.Cancelling, RunStatus.Cancelled, "Сотрудник отключён");
                else if (pauses.Covers(s, run) && run.Status is not (RunStatus.Paused or RunStatus.Cancelling))
                    StopRun(s, run, RunStatus.PauseRequested, RunStatus.Paused, "Пауза");

                if (run.Status is RunStatus.PauseRequested or RunStatus.Cancelling)
                {
                    if (activeRunIds.Contains(run.Id))
                        cancel.Add(run.Id);
                    else if (!run.PotentiallyActive)
                        lifecycle.SetStatus(s, run, run.Status == RunStatus.PauseRequested ? RunStatus.Paused : RunStatus.Cancelled,
                            "Процесса нет: остановка подтверждена");
                }
            }
            return cancel;
        });
        foreach (var id in toCancel)
            cancelActive(id);
    }

    /// <summary>RetryPending -> Failed (reason kept) plus a new Queued attempt linked to it.</summary>
    public void FireDueRetries() => store.Write(s =>
    {
        var pauses = PauseIndex.Load(s);
        foreach (var run in s.Runs.ListNonTerminal().Where(r => r.Status == RunStatus.RetryPending && r.NextAttemptAt <= s.Now))
        {
            if (pauses.Covers(s, run))
                continue;
            var agent = s.Teams.GetAgent(run.AgentId)!;
            var ticket = s.Tickets.Get(run.TicketId)!;
            lifecycle.SetStatus(s, run, RunStatus.Failed, run.WaitReason ?? "Временный сбой");
            if (ticket.IsTerminal || ticket.AssignmentEpoch != run.AssignmentEpoch || !agent.IsEnabled)
                continue;
            if (lifecycle.CreateRun(s, agent, ticket, run.Id, isRetry: true) is null)
            {
                workflow.Block(s, ticket, "Бюджет поручения исчерпан: нужен ручной повтор или увеличение бюджета");
                continue;
            }
            workflow.Unblock(s, ticket, "Автоматический повтор");
            log.Emit(s, EventScope.Of(ticket), EventTypes.AgentRecovered, $"{agent.Name}: новая попытка после временного сбоя");
        }
        return 0;
    });

    public bool IsPaused(AgentRun run) => store.Read(s => PauseIndex.Load(s).Covers(s, run));

    private void StopRun(IDataSession s, AgentRun run, RunStatus whenActive, RunStatus whenIdle, string reason)
    {
        if (run.Status == RunStatus.Running || (run.Status == RunStatus.PauseRequested && whenActive == RunStatus.Cancelling))
            lifecycle.SetStatus(s, run, whenActive, reason);
        else if (run.Status is RunStatus.Queued or RunStatus.Waiting or RunStatus.RetryPending)
            lifecycle.SetStatus(s, run, whenIdle, reason);
        else if (run.Status == RunStatus.Paused && whenIdle == RunStatus.Cancelled)
            lifecycle.SetStatus(s, run, RunStatus.Cancelled, reason);
    }
}

/// <summary>Active pause scopes: a team, or a ticket together with all its descendants.</summary>
public sealed class PauseIndex
{
    private readonly HashSet<Guid> _teams;
    private readonly HashSet<Guid> _tickets;

    private PauseIndex(IReadOnlyList<PauseScope> scopes)
    {
        _teams = scopes.Where(p => p.Kind == PauseScopeKind.Team).Select(p => p.ScopeId).ToHashSet();
        _tickets = scopes.Where(p => p.Kind == PauseScopeKind.Ticket).Select(p => p.ScopeId).ToHashSet();
    }

    public static PauseIndex Load(IDataSession s) => new(s.Runs.ListActivePauses());

    public bool Covers(IDataSession s, AgentRun run) => _teams.Contains(run.TeamId) || CoversTicket(s, run.TicketId);

    public bool CoversTicket(IDataSession s, Guid ticketId)
    {
        if (_tickets.Count == 0)
            return false;
        Guid? current = ticketId;
        var guard = 0;
        while (current is { } id && guard++ < 10_000)
        {
            if (_tickets.Contains(id))
                return true;
            current = s.Tickets.Get(id)?.ParentTicketId;
        }
        return false;
    }
}
