using Harness.Core.Commands;

namespace Harness.Core.Tools;

/// <summary>
/// The I/O boundary behind ToolBroker. Executors validate/normalize their own payload and enforce
/// resource-specific guards. They never own run identity, replay, approvals or journal transitions.
/// Prepare must not change external state; Execute runs outside a database transaction.
/// </summary>
public interface IToolExecutor
{
    IReadOnlySet<string> Operations { get; }
    PreparedToolOperation Prepare(RunContext context, AgentCommand command);
    Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, AgentCommand normalizedCommand, CancellationToken ct);
}

public sealed record ToolExecutionContext(RunContext Run, long PolicyVersion)
{
    /// <summary>The journal row of this call; backups and effects are linked to it.</summary>
    public Guid InvocationId { get; init; }
    /// <summary>
    /// Records the planned effect (JSON) durably before the side effect. Reconciliation of an
    /// OutcomeUnknown compares it with reality. Throws when storage cannot record it: then nothing is done.
    /// </summary>
    public Action<string> RecordEffect { get; init; } = _ => { };
}

public sealed record PreparedToolOperation(AgentCommand Command, long PolicyVersion, bool RequiresApproval,
    string SafeArgumentsJson, string Description, string Preview = "")
{
    /// <summary>Main affected object shown in the journal and the approval queue.</summary>
    public string? Target { get; init; }
}

public sealed record ToolExecutionResult(object Value, string Summary, bool Truncated = false)
{
    public string? BeforeVersion { get; init; }
    public string? AfterVersion { get; init; }
    public Guid? BackupId { get; init; }
}

/// <summary>An executor can prove that no side effect occurred. Other failures remain Unknown.</summary>
public sealed class ToolNotExecutedException(string message, Exception? inner = null, string? code = null) : Exception(message, inner)
{
    /// <summary>Normalized error code (Conflict, QuotaExceeded, DiskFull ...); taken from an inner HarnessException when not given.</summary>
    public string Code { get; } = code ?? (inner as HarnessException)?.Code ?? "ToolFailure";
}
