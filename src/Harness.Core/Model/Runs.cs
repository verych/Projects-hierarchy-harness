namespace Harness.Core.Model;

/// <summary>One execution attempt. Terminal states: Completed, Failed, Cancelled, Interrupted.</summary>
public sealed class AgentRun
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public Guid TeamId { get; init; }
    public Guid TicketId { get; init; }
    public long AssignmentEpoch { get; init; }
    public RunStatus Status { get; set; }
    public string? WaitReason { get; set; }
    public long ConfigVersion { get; init; }
    /// <summary>Immutable settings snapshot taken when the run was created.</summary>
    public string ConfigSnapshotJson { get; init; } = "{}";
    public Guid? PreviousRunId { get; init; }
    public int Turns { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? LastProgressAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public string? Error { get; set; }
    /// <summary>Set when stop of the external process could not be confirmed.</summary>
    public bool PotentiallyActive { get; set; }

    public bool IsTerminal => Status is RunStatus.Completed or RunStatus.Failed or RunStatus.Cancelled or RunStatus.Interrupted;

    /// <summary>Waiting, Paused and RetryPending do not hold an LLM slot (spec 05 scheduler contract).</summary>
    public bool HoldsSlot => Status is RunStatus.Running or RunStatus.PauseRequested or RunStatus.Cancelling;
}

public sealed class AgentSession
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public string ProviderId { get; init; } = "";
    public Guid? ProfileId { get; init; }
    /// <summary>Model compatibility key; a different family means a new provider session.</summary>
    public string ModelKey { get; init; } = "";
    /// <summary>User task the session belongs to: a new task starts a new provider session, so the model does not resume another task.</summary>
    public Guid? RootTicketId { get; init; }
    public string? ProviderSessionId { get; set; }
    /// <summary>Last personal history entry already known to the provider session (delta on resume).</summary>
    public long LastSentEntryId { get; set; }
    public string State { get; set; } = "Active";
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Shared budget of one root assignment; descendants never reset it.</summary>
public sealed class RootBudget
{
    public Guid RootTicketId { get; init; }
    public int MaxRuns { get; set; }
    public int MaxTickets { get; set; }
    public int MaxRetries { get; set; }
    public DateTime? Deadline { get; set; }
    public int UsedRuns { get; set; }
    public int UsedTickets { get; set; }
    public int UsedRetries { get; set; }

    public string? ExhaustedReason(DateTime now) =>
        UsedRuns >= MaxRuns ? $"Исчерпан лимит запусков ({MaxRuns})"
        : UsedTickets >= MaxTickets ? $"Исчерпан лимит подзадач ({MaxTickets})"
        : Deadline is { } d && now > d ? "Истёк срок поручения"
        : null;
}

public sealed record FailureRecord
{
    public Guid Id { get; init; }
    public Guid AgentId { get; init; }
    public Guid? TicketId { get; init; }
    public Guid? RunId { get; init; }
    public FailureKind Kind { get; init; }
    public DateTime OccurredAt { get; init; }
    /// <summary>Observed facts only: HTTP status, exit code, CLI message (masked).</summary>
    public string Evidence { get; init; } = "";
    public DateTime? LastProgressAt { get; init; }
    /// <summary>Only when the provider actually reported it.</summary>
    public DateTime? RetryAfter { get; init; }
    public IReadOnlyList<string> RecoveryOptions { get; init; } = [];
}

public sealed record PauseScope(Guid Id, PauseScopeKind Kind, Guid ScopeId, DateTime CreatedAt, bool IsActive);

public sealed record AvailabilitySnapshot(string ProviderKey, Availability Availability, string Reason, DateTime CheckedAt);
