using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools;

/// <summary>
/// The single tool entry point for JSON commands and scoped provider sessions. Identity, durable
/// idempotency and approval replay live here; adding a transport must not add another execution path.
/// </summary>
public sealed class ToolBroker : IToolGateway
{
    private const int MaxPayloadChars = 1024 * 1024;
    private readonly IHarnessStore _store;
    private readonly ToolJournal _journal;
    private readonly IReadOnlyDictionary<string, IToolExecutor> _executors;

    public ToolBroker(IHarnessStore store, RuntimeLog log, ApprovalService approvals, IEnumerable<IToolExecutor> executors)
    {
        _store = store;
        _journal = new ToolJournal(store, log, approvals);
        _executors = executors.SelectMany(e => e.Operations.Select(name => (name, e)))
            .ToDictionary(x => x.name, x => x.e, StringComparer.Ordinal);
    }

    public Task<CommandOutcome> ExecuteAsync(RunContext context, AgentCommand command, CancellationToken ct)
        => ExecuteAsync(context.Run.Id, command, ct);

    /// <summary>Host-only API. Never deserialize runId from tool arguments or an unauthenticated IPC client.</summary>
    internal async Task<CommandOutcome> ExecuteAsync(Guid runId, AgentCommand command, CancellationToken ct,
        long? boundPolicyVersion = null)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            Validate(command);
            var context = Authorize(runId, command.Operation, boundPolicyVersion);
            var previous = _store.Read(s => s.Tools.FindInvocation(runId, command.CommandId));
            if (previous is not null)
            {
                Authorize(runId, command.Operation, previous.PolicyVersion);
                if (previous.RequestHash != CommandProcessor.Hash(command))
                    throw HarnessException.Conflict("ToolCallId уже использован с другими аргументами.");
                return Replay(previous);
            }
            var prepared = _executors[command.Operation].Prepare(context, command);
            if (prepared.Command.CommandId != command.CommandId || prepared.Command.Operation != command.Operation
                || prepared.Command.ExpectedVersion != command.ExpectedVersion)
                throw new InvalidOperationException("Executor normalization changed the command identity.");
            if (boundPolicyVersion is { } bound && prepared.PolicyVersion != bound)
                throw HarnessException.Denied("Права изменились во время подготовки вызова.");
            var (invocation, created) = _journal.Reserve(runId, command, prepared);
            if (!created || invocation.State == ToolInvocationState.WaitingApproval)
                return Replay(invocation, replayed: !created);
            return await ExecuteReservedAsync(invocation, hostReplay: false, ct);
        }
        catch (HarnessException ex)
        {
            return _journal.Reject(runId, command.Operation, ex);
        }
    }

    /// <summary>
    /// Called by RunExecutor before any next model turn. The same Waiting run is claimed by the
    /// scheduler; only Core consumes approvals and executes the stored arguments, never new model text.
    /// Returns true while a decision is still pending, so the scheduler releases its slot again.
    /// </summary>
    public async Task<bool> ResumeApprovedAsync(Guid runId, CancellationToken ct)
    {
        var pending = false;
        foreach (var invocation in _store.Read(s => s.Tools.ListWaitingInvocations(runId)))
        {
            var approval = _store.Read(s => s.Tools.GetApproval(invocation.ApprovalId!.Value));
            if (approval is { State: ApprovalState.Pending } && approval.ExpiresAt > DateTime.UtcNow)
            {
                pending = true;
                continue;
            }
            var outcome = await ExecuteReservedAsync(invocation, hostReplay: true, ct);
            if (outcome.OutcomeUnknown)
                throw new HarnessException("OutcomeUnknown", outcome.Error ?? "Неизвестный исход инструмента.");
        }
        return pending;
    }

    /// <summary>Operations with a registered executor (tool names and legacy aliases).</summary>
    public IReadOnlyCollection<string> Operations => _executors.Keys.ToArray();

    /// <summary>
    /// A per-turn capability in memory. <paramref name="admitted"/> is the tool list admitted for the turn
    /// (null: everything the policy grants, for host-trusted callers); it can only narrow the policy.
    /// </summary>
    public ToolSession OpenSession(Guid runId, TimeSpan lifetime, IReadOnlyCollection<string>? admitted = null)
    {
        if (lifetime <= TimeSpan.Zero || lifetime > TimeSpan.FromHours(1))
            throw HarnessException.Invalid("Недопустимый срок привязки инструментов.");
        return _store.Read(s =>
        {
            var context = ToolRunAccess.RequireRunning(s, runId);
            var policy = s.Settings.GetPolicy(context.Agent.Id);
            var tools = _executors.Keys.Where(op => ToolCatalog.IsGranted(policy, op) && (admitted is null || admitted.Contains(op)))
                .Order(StringComparer.Ordinal).ToArray();
            return new ToolSession(this, runId, policy.Version, tools, s.Now + lifetime);
        });
    }

    private RunContext Authorize(Guid runId, string operation, long? policyVersion) => _store.Read(s =>
    {
        var context = ToolRunAccess.RequireRunning(s, runId);
        var policy = s.Settings.GetPolicy(context.Agent.Id);
        ToolRunAccess.RequireTool(policy, operation);
        if (policyVersion is { } version && policy.Version != version)
            throw HarnessException.Denied("Привязка инструментов устарела после изменения прав.");
        return context;
    });

    private async Task<CommandOutcome> ExecuteReservedAsync(ToolInvocation reserved, bool hostReplay, CancellationToken ct)
    {
        var started = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            var context = Authorize(reserved.RunId, reserved.Tool, reserved.PolicyVersion);
            if (!_executors.TryGetValue(reserved.Tool, out var executor))
                throw HarnessException.Denied("Исполнитель инструмента больше не подключён.");
            var command = JsonSerializer.Deserialize<AgentCommand>(reserved.ArgumentsJson!, CommandJson.Options)!;
            if (CommandProcessor.Hash(command) != reserved.ArgsHash)
                throw HarnessException.Denied("Сохранённые аргументы инструмента повреждены.");
            if (_journal.Start(reserved.Id, hostReplay) is null)
                return Replay(_store.Read(s => s.Tools.GetInvocation(reserved.Id))!);
            started = true;
            var result = await executor.ExecuteAsync(new ToolExecutionContext(context, reserved.PolicyVersion!.Value)
            {
                InvocationId = reserved.Id,
                RecordEffect = effect => _journal.RecordEffect(reserved.Id, effect),
            }, command, ct);
            return _journal.Finish(reserved.Id, CommandOutcome.Success(result.Value), ToolInvocationState.Completed,
                result.Summary, result.Truncated, hostReplay, result: result);
        }
        catch (StorageWriteException)
        {
            throw; // leave the intent/Started durable; recovery will not replay an uncertain effect
        }
        catch (Exception ex)
        {
            var knownNoEffect = !started || ex is ToolNotExecutedException;
            var state = knownNoEffect ? ToolInvocationState.Failed : ToolInvocationState.OutcomeUnknown;
            var code = knownNoEffect ? (ex as HarnessException)?.Code ?? (ex as ToolNotExecutedException)?.Code ?? "ToolFailure" : "OutcomeUnknown";
            var failure = CommandOutcome.Rejected(code, ex.Message) with { OutcomeUnknown = state == ToolInvocationState.OutcomeUnknown };
            var outcome = _journal.Finish(reserved.Id, failure, state, ex.Message,
                hostReplay: hostReplay, startedByCaller: started);
            if (ex is OperationCanceledException)
                throw;
            if (ex is not (HarnessException or ToolNotExecutedException or IOException or UnauthorizedAccessException
                or System.ComponentModel.Win32Exception))
                throw;
            return outcome;
        }
    }

    private void Validate(AgentCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.CommandId) || command.CommandId.Length > 100
            || command.Payload.ValueKind != JsonValueKind.Object)
            throw HarnessException.Invalid("Неверный ToolCallId или payload инструмента.");
        // The same bound as one bridge message; fs_write content up to its schema limit fits.
        if (command.Payload.GetRawText().Length > MaxPayloadChars)
            throw HarnessException.Invalid($"Аргументы {command.Operation} больше {MaxPayloadChars / 1024} КБ: " +
                "большой текст пиши частями, fs_write с append по разделу за вызов.");
        if (!_executors.ContainsKey(command.Operation))
            throw HarnessException.Denied("Инструмент не зарегистрирован в Core.");
        if (ToolCatalog.Find(command.Operation) is { } definition)
            ToolSchema.Validate(definition.Schema, command.Payload);
    }

    private static CommandOutcome Replay(ToolInvocation invocation, bool replayed = true)
    {
        if (invocation.OutcomeJson is { } outcome)
            return JsonSerializer.Deserialize<CommandOutcome>(outcome, CommandJson.Options)! with { Replayed = replayed };
        if (invocation.State == ToolInvocationState.WaitingApproval)
            return new CommandOutcome(false, JsonSerializer.Serialize(new { code = "ApprovalRequired",
                approvalId = invocation.ApprovalId, operationId = invocation.Id }, CommandJson.Options), null, replayed)
                { AwaitingApproval = true };
        var code = invocation.State switch
        {
            ToolInvocationState.OutcomeUnknown => "OutcomeUnknown",
            ToolInvocationState.Failed => "ToolFailure",
            _ => "ToolInProgress",
        };
        return CommandOutcome.Rejected(code,
            "Вызов уже принят. Повторное исполнение запрещено.") with { Replayed = replayed, OutcomeUnknown = code == "OutcomeUnknown" };
    }
}
