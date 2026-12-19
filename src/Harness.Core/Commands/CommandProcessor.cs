using System.Security.Cryptography;
using System.Text;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tickets;

namespace Harness.Core.Commands;

/// <summary>Executes file tools outside the database transaction with an intent/result journal.</summary>
public interface IToolGateway
{
    Task<CommandOutcome> ExecuteAsync(RunContext ctx, AgentCommand cmd, CancellationToken ct);
}

/// <summary>
/// Validates and executes model commands for a trusted run context: closed operation set, strict
/// payloads, current assignment, idempotency by author+CommandId, one transaction per command.
/// </summary>
public sealed class CommandProcessor
{
    // One bridge message; each field keeps its own limit, fs_write content up to its schema limit fits.
    private const int MaxPayloadChars = 1024 * 1024;
    private readonly IHarnessStore _store;
    private readonly RuntimeLog _log;
    private readonly IToolGateway? _tools;
    private readonly AssigneeCommands _assignee;
    private readonly DelegationCommands _delegation;
    private readonly ArtifactCommands _artifacts;

    /// <summary>An employee with direct reports must SetPlan before delegating or reporting (on by default).</summary>
    public bool RequirePlan { get; set; } = true;

    /// <summary>Set by the runtime once the schedule service exists; without it schedule commands are refused.</summary>
    public Schedules.ScheduleCommands? Schedules { get; set; }

    public CommandProcessor(IHarnessStore store, RuntimeLog log, TicketWorkflow workflow, TicketControl control, Mailbox mail,
        Func<AppLimits> limits, IToolGateway? tools)
    {
        _store = store;
        _log = log;
        _tools = tools;
        _assignee = new AssigneeCommands(workflow, mail);
        _delegation = new DelegationCommands(workflow, control, mail, limits);
        _artifacts = new ArtifactCommands(mail);
    }

    /// <summary>
    /// Broker tools go through the turn's session when the runtime requires one: a turn without an
    /// admitted session (NoTools, no grants) has no tools at all, whatever the model writes.
    /// </summary>
    public async Task<CommandOutcome> ExecuteAsync(RunContext ctx, AgentCommand cmd, CancellationToken ct,
        Tools.ToolSession? session = null, bool requireSession = false)
    {
        if (EnvelopeProblem(cmd) is { } problem)
            return Reject(ctx, cmd, null, "Validation", problem);
        if (Operations.IsBrokerTool(cmd.Operation))
        {
            if (session is not null)
                return await session.CallAsync(cmd, ct);
            return _tools is null || requireSession
                ? Reject(ctx, cmd, null, "AccessDenied", "Инструменты не выданы этому ходу.")
                : await _tools.ExecuteAsync(ctx, cmd, ct);
        }

        var hash = Hash(cmd);
        var readOnly = Operations.ReadOnly.Contains(cmd.Operation);
        try
        {
            return _store.Write(s =>
            {
                // A repeat of an executed command (same id, same content) is replayed, whenever it was executed. The same id
                // with other content is a conflict inside one run; from an earlier run it is a new command (models reuse ids
                // like "submit" in every run). A rejected command changed nothing and is simply executed again.
                if (!readOnly && s.Messages.GetProcessed(ctx.AuthorKey, cmd.CommandId) is { } done
                    && !done.ResultJson.StartsWith("{\"error\"", StringComparison.Ordinal))
                {
                    if (done.PayloadHash == hash)
                        return new CommandOutcome(true, done.ResultJson, null, Replayed: true);
                    if (ctx.Run.StartedAt is not { } started || done.At >= started)
                        throw HarnessException.Conflict($"CommandId {cmd.CommandId} уже использован в этом запуске с другим содержимым: дай новой команде новый commandId.");
                }
                var trusted = RequireCurrent(s, ctx);
                var outcome = CommandOutcome.Success(Dispatch(s, trusted, cmd));
                if (!readOnly)
                    s.Messages.ReplaceProcessed(new ProcessedCommand(ctx.AuthorKey, cmd.CommandId, hash, outcome.ResultJson, s.Now));
                _log.Emit(s, EventScope.Of(ctx.Run), EventTypes.AgentWorking, $"{trusted.Agent.Name}: {cmd.Operation}",
                    detail: readOnly ? EventDetail.Detailed : EventDetail.Brief, details: new { cmd.CommandId, cmd.Operation });
                return outcome;
            });
        }
        catch (HarnessException ex)
        {
            return Reject(ctx, cmd, readOnly ? null : hash, ex.Code, ex.Message);
        }
        catch (ConcurrencyException ex)
        {
            return Reject(ctx, cmd, null, "Conflict", ex.Message);
        }
    }

    /// <summary>The run must be active, the agent enabled and the assignment of the run ticket current.</summary>
    internal static RunContext RequireCurrent(IDataSession s, RunContext ctx)
    {
        var run = s.Runs.Get(ctx.Run.Id);
        if (run is null || run.Status != RunStatus.Running)
            throw HarnessException.Denied("Вне активного запуска у модели нет полномочий агента.");
        var agent = s.Teams.GetAgent(run.AgentId);
        if (agent is null || agent.IsArchived || !agent.IsEnabled)
            throw HarnessException.Denied("Сотрудник отключён: новые действия запрещены.");
        var ticket = s.Tickets.Get(run.TicketId);
        if (ticket is null || ticket.AssignedToAgentId != agent.Id || ticket.AssignmentEpoch != run.AssignmentEpoch)
            throw HarnessException.Denied("Назначение этого запуска устарело: тикет передан другому исполнителю.");
        if (ticket.IsTerminal)
            throw HarnessException.Denied("Тикет запуска уже закрыт.");
        if (s.Tickets.GetAction(ticket.Id) is not null)
            throw HarnessException.Denied("Над тикетом выполняется отмена или переназначение: новые действия запрещены.");
        return new RunContext(run, agent);
    }

    private object Dispatch(IDataSession s, RunContext ctx, AgentCommand cmd)
    {
        var p = new Payload(cmd.Payload) { ShortIds = prefix => ResolveShortId(s, ctx, prefix) };
        var runTicket = s.Tickets.Get(ctx.Run.TicketId)!;
        if (RequirePlan && cmd.Operation is Operations.CreateChildTicket or Operations.SubmitReport)
            AssigneeCommands.RequirePlan(s, ctx, runTicket);
        if (RequirePlan && cmd.Operation == Operations.SubmitReport)
            AssigneeCommands.RemindUnusedReports(s, ctx, runTicket);
        return cmd.Operation switch
        {
            Operations.ListDirectReports => _delegation.ListDirectReports(s, ctx, p),
            Operations.ReadTicket => _assignee.ReadTicket(s, ctx, p),
            Operations.CreateChildTicket => _delegation.CreateChildTicket(s, ctx, runTicket, p),
            Operations.SendParentMessage => _assignee.SendParentMessage(s, ctx, runTicket, p),
            Operations.SendChildMessage => _delegation.SendChildMessage(s, ctx, p),
            Operations.SubmitReport => _assignee.SubmitReport(s, ctx, runTicket, p, RequirePlan),
            Operations.SetPlan => _assignee.SetPlan(s, ctx, runTicket, p, RequirePlan),
            Operations.AcceptResult => _delegation.AcceptResult(s, ctx, p, RequirePlan),
            Operations.RequestChanges => _delegation.RequestChanges(s, ctx, p),
            Operations.SetBlocked => _assignee.SetBlocked(s, ctx, runTicket, p),
            Operations.RequestRetry => _delegation.RequestRetry(s, ctx, p),
            Operations.ReassignTicket => _delegation.TicketAction(s, ctx, p, TicketActionKind.Reassign, cmd.ExpectedVersion),
            Operations.CancelTicket => _delegation.TicketAction(s, ctx, p, TicketActionKind.Cancel, cmd.ExpectedVersion),
            Operations.FailTicket => _delegation.TicketAction(s, ctx, p, TicketActionKind.Fail, cmd.ExpectedVersion),
            Operations.ReadArtifact => _artifacts.ReadArtifact(s, ctx, p),
            Operations.ShareArtifact => _artifacts.ShareArtifact(s, ctx, runTicket, p),
            Operations.RequestSchedule => ScheduleOps().Request(s, ctx, p),
            Operations.ListOwnSchedules => ScheduleOps().ListOwn(s, ctx, p),
            Operations.GetScheduleStatus => ScheduleOps().Status(s, ctx, p),
            Operations.PauseOwnSchedule => ScheduleOps().SetState(s, ctx, p, ScheduleState.Paused),
            Operations.CancelOwnSchedule => ScheduleOps().SetState(s, ctx, p, ScheduleState.Cancelled),
            _ => throw HarnessException.Invalid($"Неизвестная операция {cmd.Operation}."),
        };
    }

    /// <summary>
    /// A unique id prefix among what the agent can already address: tickets where it is creator or assignee,
    /// its team's employees and artifacts granted to it. Ambiguous or unknown prefixes resolve to nothing.
    /// </summary>
    private static Guid? ResolveShortId(IDataSession s, RunContext ctx, string prefix)
    {
        var ids = s.Tickets.ListByTeam(ctx.Agent.TeamId).Where(t => TicketAccess.RoleOf(ctx.Agent.Id, t) != TicketRole.None).Select(t => t.Id)
            .Concat(s.Teams.ListAgents(ctx.Agent.TeamId, false).Select(a => a.Id))
            .Concat(s.Tools.ListGrantedTo(ctx.Agent.Id).Select(a => a.Id))
            .Where(id => id.ToString().StartsWith(prefix, StringComparison.Ordinal)).Distinct().Take(2).ToList();
        return ids.Count == 1 ? ids[0] : null;
    }

    private Schedules.ScheduleCommands ScheduleOps() => Schedules ?? throw HarnessException.Denied("Расписания недоступны в этой установке.");

    private CommandOutcome Reject(RunContext ctx, AgentCommand cmd, string? hash, string code, string error)
    {
        var outcome = CommandOutcome.Rejected(code, error);
        try
        {
            _store.Write(s =>
            {
                if (hash is not null && (s.Messages.GetProcessed(ctx.AuthorKey, cmd.CommandId) is not { } prior
                    || prior.ResultJson.StartsWith("{\"error\"", StringComparison.Ordinal)))
                    s.Messages.ReplaceProcessed(new ProcessedCommand(ctx.AuthorKey, cmd.CommandId, hash, outcome.ResultJson, s.Now));
                return _log.Emit(s, EventScope.Of(ctx.Run), EventTypes.CommandRejected,
                    $"Отклонена команда {Safe(cmd.Operation)}: {error}", EventSeverity.Warning, EventDetail.Brief,
                    new { commandId = Safe(cmd.CommandId), operation = Safe(cmd.Operation), code });
            });
        }
        catch (StorageWriteException)
        {
            // The outcome is still a rejection; the write fault itself stops the scheduler.
        }
        return outcome;
    }

    private static string? EnvelopeProblem(AgentCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.CommandId) || cmd.CommandId.Length > 100)
            return "commandId обязателен (до 100 символов).";
        if (!Operations.All.Contains(cmd.Operation))
            return $"Операция \"{Safe(cmd.Operation)}\" не входит в разрешённый набор.";
        if (cmd.Payload.GetRawText().Length > MaxPayloadChars)
            return $"payload больше {MaxPayloadChars / 1024} КБ: большой текст пиши частями, fs_write с append по разделу за вызов.";
        return null;
    }

    internal static string Hash(AgentCommand cmd) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{cmd.Operation}\n{cmd.ExpectedVersion}\n{cmd.Payload.GetRawText()}")));

    private static string Safe(string? s) => s is null ? "" : s.Length > 60 ? s[..60] : s;
}
