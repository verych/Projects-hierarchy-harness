using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.Core.Runtime;

/// <summary>
/// Runs before the scheduler (spec 05 restart): unfinished runs (except those merely waiting for messages) become Interrupted, their open tickets
/// Blocked, started tool invocations Unknown. Nothing dangerous is restarted automatically; pauses and
/// disabled agents stay as they were. The inbox is untouched, so no addressed message is lost.
/// </summary>
public sealed class StartupRecovery(IHarnessStore store, RuntimeLog log, RunLifecycle lifecycle, TicketWorkflow workflow)
{
    public sealed record Report(int InterruptedRuns, int BlockedTickets, int UnknownTools);

    public Report Recover() => store.Write(s =>
    {
        // A run waiting for messages has no process and nothing in flight: it keeps waiting and the next message wakes it.
        // Waits on a tool approval are not kept: the restart voids the approval below.
        var inFlight = s.Tools.ListUnfinishedInvocations().Select(i => i.RunId).ToHashSet();
        var runs = s.Runs.ListNonTerminal()
            .Where(r => r.Status != RunStatus.Waiting || r.PotentiallyActive || inFlight.Contains(r.Id)).ToList();
        var blocked = new HashSet<Guid>();
        foreach (var run in runs)
        {
            // Agent processes run inside a kill-on-close job object, so they ended with the previous app process.
            lifecycle.Interrupt(s, run, "Прерван перезапуском приложения");
            var ticket = s.Tickets.Get(run.TicketId)!;
            if (!ticket.IsTerminal && ticket.Status != TicketStatus.Blocked && ticket.AssignmentEpoch == run.AssignmentEpoch
                && s.Tickets.GetAction(ticket.Id) is null)
            {
                workflow.Block(s, ticket, "Прерван перезапуском: требуется решение о продолжении");
                blocked.Add(ticket.Id);
            }
        }

        var unknown = 0;
        foreach (var inv in s.Tools.ListUnfinishedInvocations())
        {
            // WaitingApproval has never entered an executor. A crash invalidates the decision,
            // but must not misreport a known unstarted action as an unknown external side effect.
            var waiting = inv.State == ToolInvocationState.WaitingApproval;
            inv.State = waiting ? ToolInvocationState.Failed : ToolInvocationState.OutcomeUnknown;
            inv.ResultSummary = waiting ? "Подтверждение аннулировано перезапуском до исполнения"
                : "Исход неизвестен: приложение завершилось во время действия";
            if (inv.ApprovalId is { } approvalId && s.Tools.GetApproval(approvalId) is { } approval
                && approval.State is ApprovalState.Pending or ApprovalState.Approved)
            {
                approval.State = ApprovalState.Expired;
                s.Tools.UpdateApproval(approval);
            }
            inv.FinishedAt = s.Now;
            s.Tools.UpdateInvocation(inv);
            if (!waiting)
                unknown++;
        }

        if (runs.Count > 0 || unknown > 0)
            log.Emit(s, new EventScope(), EventTypes.AgentRecovered,
                $"Восстановление после рестарта: прервано запусков {runs.Count}, заблокировано задач {blocked.Count}, неизвестных действий {unknown}",
                runs.Count > 0 ? EventSeverity.Warning : EventSeverity.Info);
        return new Report(runs.Count, blocked.Count, unknown);
    });
}
