namespace Harness.Core.Model;

/// <summary>Assignment along exactly one edge of the tree (spec 04, section 7).</summary>
public sealed class Ticket
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public Guid? ParentTicketId { get; init; }
    /// <summary>The user's root ticket of this whole delegation tree; owner of the shared budget.</summary>
    public Guid RootTicketId { get; init; }
    public TicketOrigin Origin { get; init; }
    /// <summary>Null only for Origin=User.</summary>
    public Guid? CreatedByAgentId { get; init; }
    public Guid AssignedToAgentId { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string AcceptanceCriteria { get; set; } = "";
    public int Priority { get; set; }
    public TicketStatus Status { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public Guid CorrelationId { get; init; }
    /// <summary>Optimistic concurrency for any change.</summary>
    public long Version { get; set; }
    /// <summary>Right of the current assignment; increments on reassignment only.</summary>
    public long AssignmentEpoch { get; set; }
    public string? BlockReason { get; set; }
    public TicketStatus? ResumeStatus { get; set; }
    /// <summary>Retry of a terminal ticket creates a new ticket that points to the previous one.</summary>
    public Guid? RetryOfTicketId { get; init; }
    /// <summary>Last official result text submitted by the assignee (Review).</summary>
    public string? ResultText { get; set; }

    public bool IsTerminal => Status is TicketStatus.Done or TicketStatus.Failed or TicketStatus.Cancelled;
}

public sealed record TicketDependency(Guid TicketId, Guid DependsOnTicketId, bool IsRequired);

public sealed record TicketAssignment(
    Guid TicketId, long AssignmentEpoch, Guid? OldAgentId, Guid NewAgentId,
    string Reason, string Initiator, string? HandoffJson, DateTime At);

public enum TicketActionKind { Cancel, Fail, Reassign }

/// <summary>
/// Cancel/Fail/Reassign request that completes only after runs of the affected work are confirmed stopped.
/// Initiator is "user", "agent" or "system".
/// </summary>
public sealed record PendingTicketAction(
    Guid TicketId, TicketActionKind Action, string Reason, string Initiator, Guid? InitiatorAgentId,
    Guid? NewAgentId, long ExpectedVersion, DateTime RequestedAt);
