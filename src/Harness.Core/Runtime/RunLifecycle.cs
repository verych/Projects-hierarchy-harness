using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>Run state changes inside the caller's transaction (spec 05 AgentRun transitions).</summary>
public sealed class RunLifecycle(RuntimeLog log)
{
    private static readonly Dictionary<RunStatus, RunStatus[]> Allowed = new()
    {
        [RunStatus.Queued] = [RunStatus.Running, RunStatus.Cancelled, RunStatus.Paused],
        [RunStatus.Running] = [RunStatus.Waiting, RunStatus.PauseRequested, RunStatus.Cancelling, RunStatus.RetryPending, RunStatus.Completed, RunStatus.Failed],
        [RunStatus.Waiting] = [RunStatus.Running, RunStatus.Paused, RunStatus.Cancelling, RunStatus.Cancelled, RunStatus.Failed],
        [RunStatus.PauseRequested] = [RunStatus.Paused, RunStatus.Cancelling, RunStatus.Failed],
        [RunStatus.Paused] = [RunStatus.Cancelled],
        [RunStatus.RetryPending] = [RunStatus.Failed, RunStatus.Paused, RunStatus.Cancelled],
        [RunStatus.Cancelling] = [RunStatus.Cancelled, RunStatus.Failed],
    };

    /// <summary>New Queued attempt for the current assignment, charged to the shared root budget.</summary>
    public AgentRun? CreateRun(IDataSession s, Agent agent, Ticket ticket, Guid? previousRunId, bool isRetry)
    {
        var budget = s.Tickets.GetBudget(ticket.RootTicketId);
        var why = budget?.ExhaustedReason(s.Now)
            ?? (isRetry && budget is not null && budget.UsedRetries >= budget.MaxRetries ? $"Исчерпан лимит повторов ({budget.MaxRetries})" : null);
        if (why is not null)
        {
            log.Emit(s, EventScope.Of(ticket), EventTypes.BudgetExhausted, $"{why}: {ticket.Title}", EventSeverity.Warning);
            return null;
        }
        if (budget is not null)
        {
            budget.UsedRuns++;
            if (isRetry)
                budget.UsedRetries++;
            s.Tickets.UpdateBudget(budget);
        }
        var run = new AgentRun
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, TeamId = agent.TeamId, TicketId = ticket.Id,
            AssignmentEpoch = ticket.AssignmentEpoch, Status = RunStatus.Queued, ConfigVersion = agent.ConfigVersion,
            ConfigSnapshotJson = (AgentSnapshot.From(agent) with { Network = Providers.NetworkProfiles.ForAgent(s, agent.Id) }).ToJson(), PreviousRunId = previousRunId, CreatedAt = s.Now,
        };
        s.Runs.Insert(run);
        log.Emit(s, EventScope.Of(run), EventTypes.RunStatusChanged, $"{agent.Name}: запуск поставлен в очередь ({ticket.Title})",
            detail: EventDetail.Detailed, details: new { previousRunId, configVersion = agent.ConfigVersion });
        return run;
    }

    public void SetStatus(IDataSession s, AgentRun run, RunStatus to, string? reason = null)
    {
        if (run.Status == to)
            return;
        if (run.IsTerminal || !Allowed[run.Status].Contains(to))
            throw new InvalidOperationException($"Недопустимый переход запуска {run.Status} -> {to}.");
        var from = run.Status;
        run.Status = to;
        run.WaitReason = to is RunStatus.Waiting or RunStatus.Paused or RunStatus.RetryPending ? reason : null;
        if (to == RunStatus.Running)
            run.StartedAt ??= s.Now;
        if (run.IsTerminal)
        {
            run.FinishedAt = s.Now;
            if (reason is not null && to != RunStatus.Completed)
                run.Error = reason;
        }
        s.Runs.Update(run);
        if (!run.HoldsSlot)
            s.Runs.ReleaseExecution(run.AgentId, run.Id);
        log.Emit(s, EventScope.Of(run), to == RunStatus.Running && from == RunStatus.Queued ? EventTypes.RunStarted : EventTypes.RunStatusChanged,
            $"Запуск: {from} -> {to}{(reason is null ? "" : " (" + reason + ")")}",
            to is RunStatus.Failed or RunStatus.Interrupted ? EventSeverity.Warning : EventSeverity.Info,
            to is RunStatus.Running or RunStatus.Waiting ? EventDetail.Detailed : EventDetail.Brief,
            new { from = from.ToString(), to = to.ToString(), reason });
    }

    /// <summary>Interrupted is only set by startup recovery; it bypasses the normal table on purpose.</summary>
    public void Interrupt(IDataSession s, AgentRun run, string reason)
    {
        var from = run.Status;
        run.Status = RunStatus.Interrupted;
        run.FinishedAt = s.Now;
        run.Error = reason;
        s.Runs.Update(run);
        s.Runs.ReleaseExecution(run.AgentId, run.Id);
        log.Emit(s, EventScope.Of(run), EventTypes.RunStatusChanged, $"Запуск прерван: {from} -> Interrupted ({reason})",
            EventSeverity.Warning, details: new { from = from.ToString(), reason });
    }

    /// <summary>Moves addressed messages of this run's context ticket into the agent's personal history.</summary>
    public int DeliverInbox(IDataSession s, AgentRun run)
    {
        var delivered = 0;
        foreach (var p in s.Messages.ListPendingFor(run.AgentId))
        {
            var target = Routing.ContextTicketFor(s, p);
            if (target.Drop)
            {
                s.Messages.SetPendingState(p.Id, DeliveryState.Dropped);
                log.Emit(s, new(run.TeamId, run.AgentId, p.TicketId, run.Id), EventTypes.CommandRejected,
                    "Устаревшее сообщение не доставлено: " + target.Reason, EventSeverity.Info, EventDetail.Diagnostic);
                continue;
            }
            if (target.TicketId != run.TicketId)
                continue;
            var message = s.Messages.Get(p.MessageId)!;
            s.History.Insert(new AgentHistoryEntry
            {
                AgentId = run.AgentId, Kind = HistoryKind.Inbound, TicketId = p.TicketId, RunId = run.Id,
                Content = Routing.FormatInbound(s, run.AgentId, message), CreatedAt = s.Now,
            });
            s.Messages.SetPendingState(p.Id, DeliveryState.Delivered);
            if (message.SenderKind == PartyKind.Agent && message.SenderAgentId is { } sender && sender != run.AgentId)
                log.Emit(s, new(run.TeamId, run.AgentId, p.TicketId, run.Id), EventTypes.ParentMessageReceived,
                    $"{s.Teams.GetAgent(run.AgentId)?.Name} получил сообщение ({message.Kind})", detail: EventDetail.Detailed);
            delivered++;
        }
        return delivered;
    }
}
