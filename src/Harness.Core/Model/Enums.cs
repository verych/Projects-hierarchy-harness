namespace Harness.Core.Model;

// Unified state model, spec 03 "Единая модель состояний". Kept together because each is a tiny closed set.

public enum TicketStatus { New, Assigned, InProgress, Blocked, Review, Done, Failed, Cancelled }

public enum RunStatus
{
    Queued, Running, PauseRequested, Paused, Waiting, RetryPending, Cancelling,
    Completed, Failed, Cancelled, Interrupted,
}

public enum AgentActivity { Idle, Running, WaitingForParent, WaitingForChildren, Paused, Disabled }

public enum Availability { Available, RateLimited, NetworkUnavailable, AuthRequired, Unknown }

public enum FailureKind
{
    RateLimited, NetworkUnavailable, AuthRequired, ProcessCrashed, ExecutionTimeout,
    ToolFailure, ProviderError, UnknownFailure,
    /// <summary>The model's own safety filter refused; not a harness permission decision and not a network fault.</summary>
    ModelRefused,
}

public enum TicketOrigin { User, Agent }

/// <summary>Who authored or receives a message. System is the runtime itself, never an LLM.</summary>
public enum PartyKind { User, Agent, System }

public enum MessageKind
{
    Assignment, Question, Answer, Progress, Report, ChangesRequested, Accepted,
    Failure, Handoff, Cancelled, Info,
}

public enum DeliveryState { Pending, Delivered, Dropped }

public enum EventSeverity { Info, Warning, Error }

/// <summary>Detail level of a runtime event; the feed filters by it (spec 03: Кратко/Подробно/Диагностика).</summary>
public enum EventDetail { Brief, Detailed, Diagnostic }

public enum HistoryKind { Inbound, ModelOutput, CommandResult, Summary, Note }

/// <summary>Tool statuses of spec 13 section 17. Pending is a durable intent; Running means the side effect may have begun.</summary>
public enum ToolInvocationState { Pending, WaitingApproval, Running, Completed, Denied, Failed, Cancelled, OutcomeUnknown }

public enum ApprovalState { Pending, Approved, Denied, Expired, Used }

public enum PauseScopeKind { Team, Ticket }
