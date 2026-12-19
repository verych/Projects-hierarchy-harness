using Harness.Core.Model;

namespace Harness.Core.Data;

// Small area contracts used inside one IDataSession. Updates with a version throw ConcurrencyException.

public interface ITeamData
{
    Team? GetTeam(Guid id);
    IReadOnlyList<Team> ListTeams(bool includeArchived);
    void InsertTeam(Team team);
    void UpdateTeam(Team team);
    Agent? GetAgent(Guid id);
    IReadOnlyList<Agent> ListAgents(Guid teamId, bool includeArchived);
    void InsertAgent(Agent agent);
    void UpdateAgent(Agent agent);
}

public interface ITicketData
{
    Ticket? Get(Guid id);
    IReadOnlyList<Ticket> ListByTeam(Guid teamId);
    IReadOnlyList<Ticket> ListByAssignee(Guid agentId);
    IReadOnlyList<Ticket> ListChildren(Guid parentTicketId);
    IReadOnlyList<Ticket> ListCreatedBy(Guid agentId);
    void Insert(Ticket ticket);
    /// <summary>Saves the ticket if the stored Version equals expectedVersion; the caller increments Version.</summary>
    void Update(Ticket ticket, long expectedVersion);
    void InsertAssignment(TicketAssignment assignment);
    IReadOnlyList<TicketAssignment> ListAssignments(Guid ticketId);
    void InsertDependency(TicketDependency dependency);
    IReadOnlyList<TicketDependency> ListDependencies(Guid ticketId);
    IReadOnlyList<TicketDependency> ListDependents(Guid dependsOnTicketId);
    RootBudget? GetBudget(Guid rootTicketId);
    void InsertBudget(RootBudget budget);
    void UpdateBudget(RootBudget budget);
    /// <summary>Throws DataIntegrityException when the ticket already has a pending action.</summary>
    void InsertAction(PendingTicketAction action);
    PendingTicketAction? GetAction(Guid ticketId);
    IReadOnlyList<PendingTicketAction> ListActions();
    void DeleteAction(Guid ticketId);
}

public interface IMessageData
{
    void Insert(TicketMessage message);
    TicketMessage? Get(Guid id);
    IReadOnlyList<TicketMessage> ListByTicket(Guid ticketId);
    void InsertPending(PendingMessage pending);
    IReadOnlyList<PendingMessage> ListReady(DateTime now, int limit);
    IReadOnlyList<PendingMessage> ListPendingFor(Guid agentId);
    void SetPendingState(Guid pendingId, DeliveryState state);
    ProcessedCommand? GetProcessed(string authorKey, string commandId);
    void InsertProcessed(ProcessedCommand command);
    /// <summary>Records the outcome over an earlier record of the same id: only used where that record was a rejection.</summary>
    void ReplaceProcessed(ProcessedCommand command);
}

public interface IHistoryData
{
    long Insert(AgentHistoryEntry entry);
    IReadOnlyList<AgentHistoryEntry> List(Guid agentId, long afterId, int limit);
    AgentSummary? GetLatestSummary(Guid agentId);
    void InsertSummary(AgentSummary summary);
    IReadOnlyList<AgentSummary> ListSummaries(Guid agentId);
    AgentMemory? GetMemory(Guid agentId);
    void UpsertMemory(AgentMemory memory);
}

public interface IRunData
{
    AgentRun? Get(Guid runId);
    void Insert(AgentRun run);
    void Update(AgentRun run);
    IReadOnlyList<AgentRun> ListNonTerminal();
    IReadOnlyList<AgentRun> ListByStatus(string status, int limit);
    IReadOnlyList<AgentRun> ListByAgent(Guid agentId, int limit);
    IReadOnlyList<AgentRun> ListByTicket(Guid ticketId);
    /// <summary>Atomic claim of execution for one AgentId. Returns false when another run owns it.</summary>
    bool TryAcquireExecution(Guid agentId, Guid runId, DateTime now);
    void ReleaseExecution(Guid agentId, Guid runId);
    Guid? GetExecutionOwner(Guid agentId);
    AgentSession? GetSession(Guid sessionId);
    AgentSession? FindActiveSession(Guid agentId, string providerId, Guid? profileId, string modelKey, Guid? rootTicketId);
    IReadOnlyList<AgentSession> ListSessions(Guid agentId);
    void InsertSession(AgentSession session);
    void UpdateSession(AgentSession session);
    void InsertFailure(FailureRecord failure);
    IReadOnlyList<FailureRecord> ListFailures(Guid? agentId, Guid? ticketId, int limit);
    IReadOnlyList<PauseScope> ListActivePauses();
    void InsertPause(PauseScope pause);
    void DeactivatePause(Guid pauseId);
}

public sealed record EventQuery
{
    public Guid? TeamId { get; init; }
    public Guid? AgentId { get; init; }
    public Guid? TicketId { get; init; }
    /// <summary>Exclusive cursor: return events with Sequence greater than this (catch-up) ...</summary>
    public long? AfterSequence { get; init; }
    /// <summary>... or smaller than this (paging back from the newest).</summary>
    public long? BeforeSequence { get; init; }
    public EventDetail MaxDetail { get; init; } = EventDetail.Detailed;
    public bool OnlyErrors { get; init; }
    public IReadOnlyList<string>? Types { get; init; }
    public string? Search { get; init; }
    public DateTime? FromUtc { get; init; }
    public DateTime? ToUtc { get; init; }
    public bool IncludeHeartbeat { get; init; }
    public int Limit { get; init; } = 200;
}

public interface IEventData
{
    /// <summary>Appends an already masked event; returns the assigned Sequence.</summary>
    long Append(RuntimeEvent ev);
    IReadOnlyList<RuntimeEvent> Query(EventQuery query);
    long MaxSequence();
}

public interface ISettingsData
{
    string? Get(string key);
    void Set(string key, string value);
    IReadOnlyList<ProviderProfile> ListProfiles();
    ProviderProfile? GetProfile(Guid id);
    void UpsertProfile(ProviderProfile profile);
    PermissionPolicy GetPolicy(Guid agentId);
    void UpsertPolicy(PermissionPolicy policy);
    void UpsertAvailability(AvailabilitySnapshot snapshot);
    IReadOnlyList<AvailabilitySnapshot> ListAvailability();
}

public interface IToolData
{
    ToolInvocation? GetInvocation(Guid id);
    ToolInvocation? FindInvocation(Guid runId, string commandId);
    IReadOnlyList<ToolInvocation> ListWaitingInvocations(Guid runId);
    bool HasUnknownInvocations(Guid runId);
    void InsertInvocation(ToolInvocation invocation);
    void UpdateInvocation(ToolInvocation invocation);
    IReadOnlyList<ToolInvocation> ListInvocations(Guid? agentId, Guid? runId, int limit);
    IReadOnlyList<ToolInvocation> ListInvocationsByTicket(Guid ticketId, long assignmentEpoch, int limit);
    IReadOnlyList<ToolInvocation> ListUnfinishedInvocations();
    void InsertApproval(Approval approval);
    void UpdateApproval(Approval approval);
    Approval? GetApproval(Guid id);
    IReadOnlyList<Approval> ListPendingApprovals();
    Approval? FindApproval(Guid runId, string argsHash);
    void InsertArtifact(Artifact artifact);
    Artifact? GetArtifact(Guid id);
    IReadOnlyList<Artifact> ListArtifactsByTicket(Guid ticketId);
    void InsertGrant(ArtifactGrant grant);
    bool HasGrant(Guid artifactId, Guid recipientAgentId);
    IReadOnlyList<Artifact> ListGrantedTo(Guid agentId);
    void InsertBackup(FileBackup backup);
    void UpdateBackup(FileBackup backup);
    FileBackup? GetBackup(Guid id);
    IReadOnlyList<FileBackup> ListBackups(Guid? runId, string? originalPath, int limit);
    /// <summary>Bytes held by Reserved and Active copies; all runs when runId is null.</summary>
    long BackupBytes(Guid? runId);
    IReadOnlyList<FileBackup> ListBackupsDue(DateTime now, int limit);
}

public interface IWorkspaceData
{
    void Insert(Workspace workspace);
    void Update(Workspace workspace);
    Workspace? Get(Guid id);
    IReadOnlyList<Workspace> ListAll();
    IReadOnlyList<Workspace> ListByTeam(Guid teamId);
    void InsertLease(WorkspaceLease lease);
    void UpdateLease(WorkspaceLease lease);
    IReadOnlyList<WorkspaceLease> ListActiveLeases(Guid workspaceId);
    IReadOnlyList<WorkspaceLease> ListAllActiveLeases();
    IReadOnlyList<WorkspaceLease> ListLeasesByAgent(Guid agentId);
}

public interface IToolModeData
{
    ToolModeEvidence? GetEvidence(string providerId, Guid? profileId, ExecutionMode mode, string transport);
    IReadOnlyList<ToolModeEvidence> ListEvidence(string providerId, Guid? profileId);
    void UpsertEvidence(ToolModeEvidence evidence);
    void InsertBinding(BrokerBinding binding);
    void UpdateBinding(BrokerBinding binding);
    BrokerBinding? GetBinding(Guid id);
    IReadOnlyList<BrokerBinding> ListBindings(Guid runId);
    IReadOnlyList<BrokerBinding> ListOpenBindings();
}

public interface IScheduleData
{
    void Insert(Schedule schedule);
    /// <summary>Saves when the stored Version equals expectedVersion; the caller increments Version.</summary>
    void Update(Schedule schedule, long expectedVersion);
    Schedule? Get(Guid id);
    IReadOnlyList<Schedule> ListDue(DateTime now, int limit);
    IReadOnlyList<Schedule> ListByTeam(Guid teamId);
    IReadOnlyList<Schedule> ListActive();
    /// <summary>Inserts the occurrence; returns false when (ScheduleId, ScheduledForUtc) already exists.</summary>
    bool TryInsertRun(ScheduleRun run);
    void UpdateRun(ScheduleRun run);
    IReadOnlyList<ScheduleRun> ListRuns(Guid scheduleId, int limit);
    IReadOnlyList<ScheduleRun> ListRunsByStatus(ScheduleRunStatus status, int limit);
}
