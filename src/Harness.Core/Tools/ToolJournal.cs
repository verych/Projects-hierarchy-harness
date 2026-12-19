using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools;

/// <summary>Short SQLite transactions only. File/process/network work belongs to the executor.</summary>
internal sealed class ToolJournal(IHarnessStore store, RuntimeLog log, ApprovalService approvals)
{
    public CommandOutcome Reject(Guid runId, string operation, HarnessException error)
    {
        try
        {
            store.Write(s => log.Emit(s, s.Runs.Get(runId) is { } run ? EventScope.Of(run) : new EventScope(),
                error.Code is "AccessDenied" or "ProtectedPath" ? EventTypes.PermissionDenied : EventTypes.CommandRejected,
                $"Инструмент отклонён: {RuntimeLog.Truncate(operation, 100)}",
                EventSeverity.Warning, details: new { error.Code, error.Message }));
        }
        catch (StorageWriteException)
        {
            // The store's WriteFault prevents subsequent execution; this remains a rejection.
        }
        return CommandOutcome.Rejected(error.Code, log.Masker.Apply(error.Message)) with { OutcomeUnknown = error.Code == "OutcomeUnknown" };
    }

    public (ToolInvocation Invocation, bool Created) Reserve(Guid runId, AgentCommand request, PreparedToolOperation prepared)
        => store.Write(s =>
        {
            var context = ToolRunAccess.RequireRunning(s, runId);
            RequirePolicy(s, context, prepared.PolicyVersion, request.Operation);
            var requestHash = CommandProcessor.Hash(request);
            if (s.Tools.FindInvocation(runId, request.CommandId) is { } existing)
            {
                if (existing.RequestHash != requestHash)
                    throw HarnessException.Conflict("ToolCallId уже использован с другими аргументами.");
                return (existing, false);
            }
            var invocation = new ToolInvocation
            {
                Id = Guid.NewGuid(), RunId = runId, AgentId = context.Agent.Id, TicketId = context.Run.TicketId,
                AssignmentEpoch = context.Run.AssignmentEpoch, Tool = request.Operation, CommandId = request.CommandId,
                RequestHash = requestHash, ArgsHash = CommandProcessor.Hash(prepared.Command),
                PolicyVersion = prepared.PolicyVersion, ArgumentsJson = JsonSerializer.Serialize(prepared.Command, CommandJson.Options),
                SafeArgsJson = log.Masker.Apply(prepared.SafeArgumentsJson), CreatedAt = s.Now, Target = prepared.Target,
                State = prepared.RequiresApproval ? ToolInvocationState.WaitingApproval : ToolInvocationState.Pending,
            };
            s.Tools.InsertInvocation(invocation);
            if (prepared.RequiresApproval)
            {
                invocation.ApprovalId = approvals.Request(s, context, request.Operation, invocation.ArgsHash,
                    prepared.Description, prepared.Preview, invocation.Id);
                s.Tools.UpdateInvocation(invocation);
            }
            return (invocation, true);
        });

    public ToolInvocation? Start(Guid invocationId, bool hostReplay) => store.Write(s =>
    {
        var invocation = s.Tools.GetInvocation(invocationId)!;
        if (invocation.State is not (ToolInvocationState.Pending or ToolInvocationState.WaitingApproval))
            return null;
        var context = ToolRunAccess.RequireRunning(s, invocation.RunId);
        RequirePolicy(s, context, invocation.PolicyVersion!.Value, invocation.Tool);
        if (invocation.State == ToolInvocationState.WaitingApproval)
        {
            if (!hostReplay)
                return null; // a model retransmission is never authority to consume an approval
            var approval = s.Tools.GetApproval(invocation.ApprovalId!.Value);
            if (approval is not { State: ApprovalState.Approved } || approval.ExpiresAt <= s.Now
                || approval.ToolInvocationId != invocation.Id || approval.RunId != invocation.RunId
                || approval.AgentId != invocation.AgentId || approval.TicketId != invocation.TicketId
                || approval.AssignmentEpoch != invocation.AssignmentEpoch || approval.ArgsHash != invocation.ArgsHash)
                throw HarnessException.Denied("Подтверждение отсутствует, истекло или относится к другой операции.");
            approval.State = ApprovalState.Used;
            s.Tools.UpdateApproval(approval);
        }
        else if (invocation.State != ToolInvocationState.Pending)
            return null;
        invocation.State = ToolInvocationState.Running;
        s.Tools.UpdateInvocation(invocation);
        log.Emit(s, EventScope.Of(context.Run), EventTypes.ToolStarted, $"{context.Agent.Name}: {invocation.Tool}",
            detail: EventDetail.Detailed, details: new { invocation.Id, invocation.CommandId, invocation.Tool });
        return invocation;
    });

    /// <summary>Durable plan of the side effect, written before it happens (spec 13 section 11, step 11).</summary>
    public void RecordEffect(Guid id, string effectJson) => store.Write(s =>
    {
        var invocation = s.Tools.GetInvocation(id)!;
        invocation.EffectJson = log.Masker.Apply(effectJson);
        s.Tools.UpdateInvocation(invocation);
        return 0;
    });

    public CommandOutcome Finish(Guid id, CommandOutcome outcome, ToolInvocationState state, string summary,
        bool truncated = false, bool hostReplay = false, bool startedByCaller = true, ToolExecutionResult? result = null) => store.Write(s =>
    {
        var invocation = s.Tools.GetInvocation(id)!;
        if (!startedByCaller && invocation.State is not (ToolInvocationState.Pending or ToolInvocationState.WaitingApproval))
            return invocation.OutcomeJson is { } recorded
                ? JsonSerializer.Deserialize<CommandOutcome>(recorded, CommandJson.Options)! with { Replayed = true }
                : CommandOutcome.Rejected("ToolInProgress", "Вызов уже исполняется другим обработчиком.");
        var safe = outcome with { ResultJson = log.Masker.Apply(outcome.ResultJson),
            Error = outcome.Error is null ? null : log.Masker.Apply(outcome.Error) };
        invocation.State = state;
        invocation.ErrorCode = safe.Ok ? null : ErrorCode(safe.ResultJson);
        invocation.ResultSummary = log.Masker.Apply(RuntimeLog.Truncate(summary, 2000));
        invocation.ResultTruncated = truncated;
        if (result is not null)
        {
            invocation.BeforeVersion = result.BeforeVersion;
            invocation.AfterVersion = result.AfterVersion;
            invocation.BackupId = result.BackupId;
        }
        invocation.OutcomeJson = JsonSerializer.Serialize(safe, CommandJson.Options);
        invocation.FinishedAt = s.Now;
        s.Tools.UpdateInvocation(invocation);
        if (!startedByCaller && invocation.ApprovalId is { } approvalId && s.Tools.GetApproval(approvalId) is { } approval
            && approval.State is ApprovalState.Pending or ApprovalState.Approved)
        {
            approval.State = ApprovalState.Expired;
            s.Tools.UpdateApproval(approval);
        }
        var run = s.Runs.Get(invocation.RunId)!;
        log.Emit(s, EventScope.Of(run), EventTypes.ToolFinished, $"{invocation.Tool}: {state}",
            state == ToolInvocationState.Completed ? EventSeverity.Info : EventSeverity.Warning,
            EventDetail.Detailed, new { invocation.Id, invocation.CommandId, state, truncated });
        if (hostReplay)
            s.History.Insert(new AgentHistoryEntry
            {
                AgentId = invocation.AgentId, RunId = invocation.RunId, TicketId = invocation.TicketId,
                Kind = HistoryKind.CommandResult, CreatedAt = s.Now,
                Content = JsonSerializer.Serialize(new { invocation.CommandId, operation = invocation.Tool, outcome = safe }, CommandJson.Options),
            });
        return safe;
    });

    private static string? ErrorCode(string resultJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            return doc.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void RequirePolicy(IDataSession s, RunContext context, long version, string operation)
    {
        var policy = s.Settings.GetPolicy(context.Agent.Id);
        ToolRunAccess.RequireTool(policy, operation);
        if (policy.Version != version)
            throw HarnessException.Denied("Права изменились: требуется новая операция и новое подтверждение.");
    }
}
