using System.Collections.Concurrent;
using Harness.Core.Commands;

namespace Harness.Core.Tools;

/// <summary>
/// Provider-facing capability: no AgentId/RunId/TicketId in CallAsync. It expires with the provider
/// turn; disposing it cannot transfer a pending approval to a new turn or revive the original run.
/// After an ApprovalRequired the turn must end: further calls are refused until Core replays the
/// approved operation itself. Authentication of the MCP bridge happens in <see cref="Bridge.BrokerHost"/>.
/// </summary>
public sealed class ToolSession : IDisposable
{
    private readonly ToolBroker _broker;
    private readonly long _policyVersion;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentQueue<ToolCallRecord> _log = new();
    private bool _closed;
    private bool _awaitingApproval;

    internal ToolSession(ToolBroker broker, Guid runId, long policyVersion, string[] tools, DateTime expiresAt)
    {
        _broker = broker;
        RunId = runId;
        _policyVersion = policyVersion;
        Tools = Array.AsReadOnly(tools);
        ExpiresAt = expiresAt;
        _lifetime.CancelAfter(TimeSpan.FromTicks(Math.Max(1, (expiresAt - DateTime.UtcNow).Ticks)));
    }

    public Guid RunId { get; }
    public DateTime ExpiresAt { get; }
    public IReadOnlyList<string> Tools { get; }

    public bool IsOpen
    {
        get { lock (_gate) return !_closed && DateTime.UtcNow < ExpiresAt; }
    }

    /// <summary>Calls made inside the provider turn (MCP, HTTP), kept for the agent's own history.</summary>
    public IReadOnlyList<ToolCallRecord> TurnLog => _log.ToArray();

    public async Task<CommandOutcome> CallAsync(AgentCommand command, CancellationToken ct, bool recordInTurnLog = false)
    {
        CancellationTokenSource linked;
        lock (_gate)
        {
            if (_closed || DateTime.UtcNow >= ExpiresAt || !Tools.Contains(command.Operation))
                return CommandOutcome.Rejected("AccessDenied", "Привязка закрыта, истекла или не разрешает инструмент.");
            if (_awaitingApproval)
                return CommandOutcome.Rejected("ApprovalPending",
                    "Операция ждёт решения пользователя. Заверши ход, ядро само выполнит её после решения.");
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        }
        CommandOutcome outcome;
        using (linked)
            outcome = await _broker.ExecuteAsync(RunId, command, linked.Token, _policyVersion);
        if (outcome.AwaitingApproval)
            lock (_gate)
                _awaitingApproval = true;
        // A change made through the tools (a file written part by part) is progress for the turn limit.
        if (outcome.Ok && !outcome.Replayed && command.Operation is not ("fs_stat" or "fs_list" or "fs_read" or "fs_search"))
            Runtime.TurnPlanner.NoteProgress(RunId);
        if (recordInTurnLog)
            _log.Enqueue(new ToolCallRecord(command.CommandId, command.Operation, outcome.Ok, outcome.ResultJson));
        return outcome;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }
}

public sealed record ToolCallRecord(string CommandId, string Operation, bool Ok, string ResultJson);

/// <summary>How a CLI starts the harness MCP server for one bound turn. Paths only, never the nonce.</summary>
public sealed record McpLaunch(string Command, IReadOnlyList<string> Args, string ServerName, IReadOnlyList<string> ToolNames);
