namespace Harness.Core.Model;

/// <summary>
/// Append-only audit record and the source of the administrative timeline. Not Event Sourcing:
/// current state lives in tables. SafeDetailsJson holds only allowed, masked diagnostic fields.
/// </summary>
public sealed record RuntimeEvent
{
    /// <summary>Monotonic number assigned by the database on commit.</summary>
    public long Sequence { get; init; }
    public Guid Id { get; init; }
    public Guid? TeamId { get; init; }
    public Guid? AgentId { get; init; }
    public Guid? TicketId { get; init; }
    public Guid? RunId { get; init; }
    public Guid CorrelationId { get; init; }
    public DateTime TimestampUtc { get; init; }
    public string Type { get; init; } = "";
    public EventSeverity Severity { get; init; }
    public EventDetail Detail { get; init; }
    public string Summary { get; init; } = "";
    public string SafeDetailsJson { get; init; } = "{}";
    /// <summary>True when a person initiated the action from the UI (audited).</summary>
    public bool ByUser { get; init; }
}

/// <summary>Event types from spec 03 plus a few runtime ones. Plain strings keep the DB readable.</summary>
public static class EventTypes
{
    public const string TeamChanged = "TeamChanged";
    public const string TaskCreated = "TaskCreated";
    public const string TaskAssigned = "TaskAssigned";
    public const string TicketStatusChanged = "TicketStatusChanged";
    public const string RunStarted = "RunStarted";
    public const string RunStatusChanged = "RunStatusChanged";
    public const string AgentWorking = "AgentWorking";
    public const string ToolStarted = "ToolStarted";
    public const string ToolFinished = "ToolFinished";
    public const string ReportSubmitted = "ReportSubmitted";
    public const string ParentMessageSent = "ParentMessageSent";
    public const string ParentMessageReceived = "ParentMessageReceived";
    public const string ChildMessageSent = "ChildMessageSent";
    public const string AgentRateLimited = "AgentRateLimited";
    public const string NetworkUnavailable = "NetworkUnavailable";
    public const string ProviderAuthFailed = "ProviderAuthFailed";
    public const string ProcessExited = "ProcessExited";
    public const string RetryScheduled = "RetryScheduled";
    public const string AgentRecovered = "AgentRecovered";
    public const string TicketReassigned = "TicketReassigned";
    public const string TaskCompleted = "TaskCompleted";
    public const string CommandRejected = "CommandRejected";
    public const string FailureRecorded = "FailureRecorded";
    public const string BudgetExhausted = "BudgetExhausted";
    public const string ContextCompacted = "ContextCompacted";
    public const string ApprovalRequested = "ApprovalRequested";
    public const string WorkspaceChanged = "WorkspaceChanged";
    public const string Heartbeat = "Heartbeat";
    public const string StorageFault = "StorageFault";
    public const string ProviderOutput = "ProviderOutput";
    // Tool broker (spec 13 section 17).
    public const string PermissionDenied = "PermissionDenied";
    public const string ApprovalResolved = "ApprovalResolved";
    public const string FileBackupCreated = "FileBackupCreated";
    public const string ToolOutcomeUnknown = "ToolOutcomeUnknown";
    public const string ToolRestored = "ToolRestored";
    public const string BridgeConnected = "BridgeConnected";
    public const string BridgeRejected = "BridgeRejected";
    public const string BindingRevoked = "BindingRevoked";
    public const string ToolModeChecked = "ToolModeChecked";
}
