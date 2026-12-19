using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tickets;

namespace Harness.Core.Tools;

/// <summary>
/// Approval of one concrete dangerous operation: bound to AgentId, RunId, AssignmentEpoch, operation,
/// argument hash and an expiry. Changed arguments produce a different hash and need a new decision.
/// A waiting run holds no LLM slot; the decision wakes Core to execute the saved operation before
/// the next model turn. The model is never instructed to replay the command itself.
/// </summary>
public sealed class ApprovalService(IHarnessStore store, RuntimeLog log, Mailbox mail)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    public Approval? Find(IDataSession s, Guid runId, string argsHash)
    {
        var a = s.Tools.FindApproval(runId, argsHash);
        if (a is { State: ApprovalState.Pending or ApprovalState.Approved } && a.ExpiresAt < s.Now)
            Expire(s, a);
        return a;
    }

    public Guid Request(IDataSession s, RunContext ctx, string tool, string argsHash, string description, string preview,
        Guid? toolInvocationId = null)
    {
        var approval = new Approval
        {
            Id = Guid.NewGuid(), AgentId = ctx.Agent.Id, RunId = ctx.Run.Id, TicketId = ctx.Run.TicketId,
            AssignmentEpoch = ctx.Run.AssignmentEpoch, Tool = tool, ArgsHash = argsHash, Description = description,
            Preview = log.Masker.Apply(RuntimeLog.Truncate(preview, 20_000)), State = ApprovalState.Pending,
            CreatedAt = s.Now, ExpiresAt = s.Now + Lifetime,
            ToolInvocationId = toolInvocationId,
        };
        s.Tools.InsertApproval(approval);
        log.Emit(s, EventScope.Of(ctx.Run), EventTypes.ApprovalRequested, $"{ctx.Agent.Name} просит подтвердить: {description}",
            EventSeverity.Warning, details: new { approvalId = approval.Id, tool });
        return approval.Id;
    }

    public IReadOnlyList<Approval> Pending()
    {
        ExpirePending();
        return store.Read(s => s.Tools.ListPendingApprovals());
    }

    /// <summary>The scheduler calls this even if the approvals panel is not open.</summary>
    public int ExpirePending()
    {
        var due = store.Read(s => s.Tools.ListPendingApprovals()
            .Where(a => a.ExpiresAt < s.Now).Select(a => a.Id).ToList());
        if (due.Count == 0)
            return 0;
        return store.Write(s =>
        {
            var count = 0;
            foreach (var id in due)
            {
                var a = s.Tools.GetApproval(id);
                if (a is not { State: ApprovalState.Pending } || a.ExpiresAt >= s.Now)
                    continue;
                Expire(s, a);
                count++;
            }
            return count;
        });
    }

    public void Decide(Guid approvalId, bool approve)
    {
        // Report expiration only after the transaction commits it; throwing inside Write would
        // roll back the state change and leave the expired request pending forever.
        var expired = store.Write(s =>
        {
            var a = s.Tools.GetApproval(approvalId) ?? throw HarnessException.NotFound("Запрос подтверждения");
            if (a.State != ApprovalState.Pending)
                throw HarnessException.Conflict($"Решение уже принято ({a.State}).");
            if (a.ExpiresAt < s.Now)
            {
                Expire(s, a);
                return true;
            }
            var run = s.Runs.Get(a.RunId);
            var invocation = a.ToolInvocationId is { } invocationId ? s.Tools.GetInvocation(invocationId) : null;
            var assignment = s.Tickets.Get(a.TicketId);
            if (run is null || run.Status is not (RunStatus.Running or RunStatus.Waiting) || run.PotentiallyActive
                || invocation is not { State: ToolInvocationState.WaitingApproval }
                || invocation.ApprovalId != a.Id || invocation.PolicyVersion != s.Settings.GetPolicy(a.AgentId).Version
                || assignment is null || assignment.IsTerminal || assignment.AssignedToAgentId != a.AgentId
                || assignment.AssignmentEpoch != a.AssignmentEpoch || s.Tickets.GetAction(a.TicketId) is not null)
                throw HarnessException.Denied("Подтверждение устарело: запуск, права или назначение изменились.");
            a.State = approve ? ApprovalState.Approved : ApprovalState.Denied;
            a.DecidedAt = s.Now;
            s.Tools.UpdateApproval(a);
            var ticket = s.Tickets.Get(a.TicketId)!;
            log.Emit(s, new EventScope(ticket.TeamId, a.AgentId, a.TicketId, a.RunId), EventTypes.ApprovalResolved,
                $"Пользователь {(approve ? "разрешил" : "отклонил")}: {a.Description}", byUser: true);
            if (ticket.AssignedToAgentId == a.AgentId && ticket.AssignmentEpoch == a.AssignmentEpoch && !ticket.IsTerminal)
            {
                mail.ToAssignee(s, ticket, PartyKind.System, null, MessageKind.Info, approve
                    ? $"Пользователь разрешил операцию: {a.Description}. Ядро выполнит сохранённый вызов; не повторяй его."
                    : $"Пользователь отклонил операцию: {a.Description}. Выбери другой путь или сообщи руководителю.");
            }
            return false;
        });
        if (expired)
            throw HarnessException.Invalid("Срок запроса истёк: агент должен запросить операцию заново.");
    }

    private void Expire(IDataSession s, Approval a)
    {
        a.State = ApprovalState.Expired;
        s.Tools.UpdateApproval(a);
        var ticket = s.Tickets.Get(a.TicketId)!;
        log.Emit(s, new EventScope(ticket.TeamId, a.AgentId, a.TicketId, a.RunId), EventTypes.ApprovalRequested,
            $"Истёк срок подтверждения: {a.Description}", EventSeverity.Warning);
        if (ticket.AssignedToAgentId == a.AgentId && ticket.AssignmentEpoch == a.AssignmentEpoch && !ticket.IsTerminal)
            mail.ToAssignee(s, ticket, PartyKind.System, null, MessageKind.Info,
                $"Срок подтверждения истёк: {a.Description}. Запроси операцию заново, если она всё ещё нужна.");
    }
}
