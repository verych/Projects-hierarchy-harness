namespace Harness.Core.Model;

/// <summary>
/// Message between participants of one assignment edge. Sender/recipient are fixed at send time,
/// so history keeps the participants even after the tree changes.
/// </summary>
public sealed record TicketMessage
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public PartyKind SenderKind { get; init; }
    public Guid? SenderAgentId { get; init; }
    public PartyKind RecipientKind { get; init; }
    public Guid? RecipientAgentId { get; init; }
    public MessageKind Kind { get; init; }
    public string Body { get; init; } = "";
    public DateTime CreatedAt { get; init; }
}

/// <summary>Durable inbox entry for an agent. In-memory signals only wake the scheduler.</summary>
public sealed record PendingMessage
{
    public Guid Id { get; init; }
    public Guid RecipientAgentId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public Guid MessageId { get; init; }
    public DeliveryState State { get; init; }
    public DateTime NextAttemptAt { get; init; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>Personal history entry of one agent. The only owner is AgentId.</summary>
public sealed record AgentHistoryEntry
{
    public long Id { get; init; }
    public Guid AgentId { get; init; }
    public HistoryKind Kind { get; init; }
    public Guid? TicketId { get; init; }
    public Guid? RunId { get; init; }
    public string Content { get; init; } = "";
    public DateTime CreatedAt { get; init; }
}

/// <summary>Versioned personal summary with provenance of the replaced entries.</summary>
public sealed record AgentSummary
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public int Version { get; init; }
    public long CoversFromEntryId { get; init; }
    public long CoversToEntryId { get; init; }
    public string Content { get; init; } = "";
    public bool IsEstimate { get; init; }
    public DateTime CreatedAt { get; init; }
}

public sealed record AgentMemory(Guid Id, Guid AgentId, string Content, DateTime UpdatedAt);

/// <summary>Idempotency record keyed by trusted author + CommandId.</summary>
public sealed record ProcessedCommand(string AuthorKey, string CommandId, string PayloadHash, string ResultJson, DateTime At);
