-- 001: teams, agents, tickets, messages/queue, history, runs, events, settings, failures.
-- Guids are TEXT, timestamps are ISO-8601 UTC TEXT, enums are TEXT names.

CREATE TABLE Team (
    Id TEXT PRIMARY KEY,
    Name TEXT NOT NULL,
    RootAgentId TEXT NOT NULL REFERENCES Agent(Id) DEFERRABLE INITIALLY DEFERRED,
    Version INTEGER NOT NULL,
    IsArchived INTEGER NOT NULL DEFAULT 0,
    CreatedAt TEXT NOT NULL
);

CREATE TABLE Agent (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id) ON DELETE RESTRICT,
    ParentId TEXT NULL REFERENCES Agent(Id) ON DELETE RESTRICT,
    Name TEXT NOT NULL,
    Role TEXT NOT NULL,
    RoleDescription TEXT NOT NULL,
    Instructions TEXT NOT NULL,
    ProviderId TEXT NOT NULL,
    ProfileId TEXT NULL,
    ModelId TEXT NOT NULL,
    ModelSettingsJson TEXT NOT NULL,
    RunSettingsJson TEXT NOT NULL,
    ContextSettingsJson TEXT NOT NULL,
    IsEnabled INTEGER NOT NULL,
    IsArchived INTEGER NOT NULL DEFAULT 0,
    ConfigVersion INTEGER NOT NULL,
    CanvasX REAL NOT NULL DEFAULT 0,
    CanvasY REAL NOT NULL DEFAULT 0,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_Agent_Team ON Agent(TeamId);
CREATE INDEX IX_Agent_Parent ON Agent(ParentId);
-- One non-archived root per team.
CREATE UNIQUE INDEX UX_Agent_OneRoot ON Agent(TeamId) WHERE ParentId IS NULL AND IsArchived = 0;

-- Parent must be in the same team. Cycles are checked in Core inside the same transaction.
CREATE TRIGGER TR_Agent_ParentSameTeam_Insert BEFORE INSERT ON Agent
WHEN NEW.ParentId IS NOT NULL AND (SELECT TeamId FROM Agent WHERE Id = NEW.ParentId) IS NOT NEW.TeamId
BEGIN SELECT RAISE(ABORT, 'parent agent belongs to another team'); END;

CREATE TRIGGER TR_Agent_ParentSameTeam_Update BEFORE UPDATE OF ParentId ON Agent
WHEN NEW.ParentId IS NOT NULL AND (SELECT TeamId FROM Agent WHERE Id = NEW.ParentId) IS NOT NEW.TeamId
BEGIN SELECT RAISE(ABORT, 'parent agent belongs to another team'); END;

CREATE TRIGGER TR_Agent_NoSelfParent BEFORE UPDATE OF ParentId ON Agent
WHEN NEW.ParentId = NEW.Id
BEGIN SELECT RAISE(ABORT, 'agent cannot be its own parent'); END;

CREATE TRIGGER TR_Agent_NoDelete BEFORE DELETE ON Agent
BEGIN SELECT RAISE(ABORT, 'agents are archived, never deleted'); END;

CREATE TRIGGER TR_Team_NoDelete BEFORE DELETE ON Team
BEGIN SELECT RAISE(ABORT, 'teams are archived, never deleted'); END;

CREATE TABLE Ticket (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id) ON DELETE RESTRICT,
    ParentTicketId TEXT NULL REFERENCES Ticket(Id) ON DELETE RESTRICT,
    RootTicketId TEXT NOT NULL,
    Origin TEXT NOT NULL,
    CreatedByAgentId TEXT NULL REFERENCES Agent(Id) ON DELETE RESTRICT,
    AssignedToAgentId TEXT NOT NULL REFERENCES Agent(Id) ON DELETE RESTRICT,
    Title TEXT NOT NULL,
    Description TEXT NOT NULL,
    AcceptanceCriteria TEXT NOT NULL,
    Priority INTEGER NOT NULL,
    Status TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL,
    CompletedAt TEXT NULL,
    CorrelationId TEXT NOT NULL,
    Version INTEGER NOT NULL,
    AssignmentEpoch INTEGER NOT NULL,
    BlockReason TEXT NULL,
    ResumeStatus TEXT NULL,
    RetryOfTicketId TEXT NULL REFERENCES Ticket(Id) ON DELETE RESTRICT,
    ResultText TEXT NULL,
    CHECK ((Origin = 'User' AND CreatedByAgentId IS NULL) OR (Origin = 'Agent' AND CreatedByAgentId IS NOT NULL))
);
CREATE INDEX IX_Ticket_Team ON Ticket(TeamId);
CREATE INDEX IX_Ticket_Assignee ON Ticket(AssignedToAgentId, Status);
CREATE INDEX IX_Ticket_Parent ON Ticket(ParentTicketId);
CREATE INDEX IX_Ticket_Creator ON Ticket(CreatedByAgentId);

CREATE TRIGGER TR_Ticket_NoDelete BEFORE DELETE ON Ticket
BEGIN SELECT RAISE(ABORT, 'tickets are never deleted'); END;

CREATE TABLE TicketAssignmentHistory (
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    OldAgentId TEXT NULL,
    NewAgentId TEXT NOT NULL,
    Reason TEXT NOT NULL,
    Initiator TEXT NOT NULL,
    HandoffJson TEXT NULL,
    At TEXT NOT NULL,
    PRIMARY KEY (TicketId, AssignmentEpoch)
);

CREATE TABLE TicketDependency (
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    DependsOnTicketId TEXT NOT NULL REFERENCES Ticket(Id),
    IsRequired INTEGER NOT NULL,
    PRIMARY KEY (TicketId, DependsOnTicketId)
);
CREATE INDEX IX_TicketDependency_On ON TicketDependency(DependsOnTicketId);

CREATE TABLE RootBudget (
    RootTicketId TEXT PRIMARY KEY REFERENCES Ticket(Id),
    MaxRuns INTEGER NOT NULL,
    MaxTickets INTEGER NOT NULL,
    MaxRetries INTEGER NOT NULL,
    Deadline TEXT NULL,
    UsedRuns INTEGER NOT NULL,
    UsedTickets INTEGER NOT NULL,
    UsedRetries INTEGER NOT NULL
);

CREATE TABLE TicketMessage (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    SenderKind TEXT NOT NULL,
    SenderAgentId TEXT NULL,
    RecipientKind TEXT NOT NULL,
    RecipientAgentId TEXT NULL,
    Kind TEXT NOT NULL,
    Body TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_TicketMessage_Ticket ON TicketMessage(TicketId, CreatedAt);

CREATE TABLE PendingMessage (
    Id TEXT PRIMARY KEY,
    RecipientAgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    MessageId TEXT NOT NULL REFERENCES TicketMessage(Id),
    DeliveryState TEXT NOT NULL,
    NextAttemptAt TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_PendingMessage_Queue ON PendingMessage(DeliveryState, RecipientAgentId, NextAttemptAt);

CREATE TABLE ProcessedCommand (
    AuthorKey TEXT NOT NULL,
    CommandId TEXT NOT NULL,
    PayloadHash TEXT NOT NULL,
    ResultJson TEXT NOT NULL,
    At TEXT NOT NULL,
    PRIMARY KEY (AuthorKey, CommandId)
);

CREATE TABLE AgentHistory (
    Id INTEGER PRIMARY KEY AUTOINCREMENT,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    Kind TEXT NOT NULL,
    TicketId TEXT NULL,
    RunId TEXT NULL,
    Content TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_AgentHistory_Agent ON AgentHistory(AgentId, Id);

CREATE TABLE AgentSummary (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    Version INTEGER NOT NULL,
    CoversFromEntryId INTEGER NOT NULL,
    CoversToEntryId INTEGER NOT NULL,
    Content TEXT NOT NULL,
    IsEstimate INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    UNIQUE (AgentId, Version)
);

CREATE TABLE AgentMemory (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL UNIQUE REFERENCES Agent(Id),
    Content TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL
);

CREATE TABLE AgentSession (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    ProviderId TEXT NOT NULL,
    ProfileId TEXT NULL,
    ModelKey TEXT NOT NULL,
    ProviderSessionId TEXT NULL,
    LastSentEntryId INTEGER NOT NULL DEFAULT 0,
    State TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    UpdatedAt TEXT NOT NULL
);
CREATE INDEX IX_AgentSession_Agent ON AgentSession(AgentId);
-- A provider session id can belong to one agent only.
CREATE UNIQUE INDEX UX_AgentSession_ProviderSession ON AgentSession(ProviderId, ProviderSessionId) WHERE ProviderSessionId IS NOT NULL;

CREATE TABLE AgentRun (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    TeamId TEXT NOT NULL REFERENCES Team(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    Status TEXT NOT NULL,
    WaitReason TEXT NULL,
    ConfigVersion INTEGER NOT NULL,
    ConfigSnapshotJson TEXT NOT NULL,
    PreviousRunId TEXT NULL,
    Turns INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL,
    StartedAt TEXT NULL,
    FinishedAt TEXT NULL,
    LastProgressAt TEXT NULL,
    NextAttemptAt TEXT NULL,
    Error TEXT NULL,
    PotentiallyActive INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IX_AgentRun_Agent ON AgentRun(AgentId, CreatedAt);
CREATE INDEX IX_AgentRun_Ticket ON AgentRun(TicketId);
CREATE INDEX IX_AgentRun_Status ON AgentRun(Status);

-- Atomic ownership of execution for one AgentId (PRIMARY KEY makes the claim atomic).
CREATE TABLE ExecutionLock (
    AgentId TEXT PRIMARY KEY REFERENCES Agent(Id),
    RunId TEXT NOT NULL REFERENCES AgentRun(Id),
    AcquiredAt TEXT NOT NULL
);

CREATE TABLE FailureRecord (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NULL,
    RunId TEXT NULL,
    Kind TEXT NOT NULL,
    OccurredAt TEXT NOT NULL,
    Evidence TEXT NOT NULL,
    LastProgressAt TEXT NULL,
    RetryAfter TEXT NULL,
    RecoveryOptionsJson TEXT NOT NULL
);
CREATE INDEX IX_FailureRecord_Agent ON FailureRecord(AgentId, OccurredAt);
CREATE INDEX IX_FailureRecord_Ticket ON FailureRecord(TicketId);

CREATE TABLE PauseScope (
    Id TEXT PRIMARY KEY,
    Kind TEXT NOT NULL,
    ScopeId TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    IsActive INTEGER NOT NULL
);

CREATE TABLE RuntimeEvent (
    Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    Id TEXT NOT NULL UNIQUE,
    TeamId TEXT NULL,
    AgentId TEXT NULL,
    TicketId TEXT NULL,
    RunId TEXT NULL,
    CorrelationId TEXT NOT NULL,
    TimestampUtc TEXT NOT NULL,
    Type TEXT NOT NULL,
    Severity TEXT NOT NULL,
    Detail INTEGER NOT NULL,
    Summary TEXT NOT NULL,
    SafeDetailsJson TEXT NOT NULL,
    ByUser INTEGER NOT NULL
);
CREATE INDEX IX_RuntimeEvent_Team ON RuntimeEvent(TeamId, Sequence);
CREATE INDEX IX_RuntimeEvent_Agent ON RuntimeEvent(AgentId, TimestampUtc);
CREATE INDEX IX_RuntimeEvent_Ticket ON RuntimeEvent(TicketId, TimestampUtc);

CREATE TRIGGER TR_RuntimeEvent_AppendOnly BEFORE UPDATE ON RuntimeEvent
BEGIN SELECT RAISE(ABORT, 'runtime events are append-only'); END;

CREATE TABLE AppSetting (
    Key TEXT PRIMARY KEY,
    Value TEXT NOT NULL
);

CREATE TABLE ProviderProfile (
    Id TEXT PRIMARY KEY,
    ProviderId TEXT NOT NULL,
    Name TEXT NOT NULL,
    SettingsJson TEXT NOT NULL,
    SecretRef TEXT NULL,
    MaxConcurrency INTEGER NOT NULL,
    IsConfirmed INTEGER NOT NULL,
    CapabilitiesJson TEXT NULL
);

CREATE TABLE PermissionPolicy (
    AgentId TEXT PRIMARY KEY REFERENCES Agent(Id),
    DirectoriesJson TEXT NOT NULL,
    AllowedToolsJson TEXT NOT NULL,
    Version INTEGER NOT NULL
);

CREATE TABLE AgentAvailabilitySnapshot (
    ProviderKey TEXT PRIMARY KEY,
    Availability TEXT NOT NULL,
    Reason TEXT NOT NULL,
    CheckedAt TEXT NOT NULL
);

-- Two-phase ticket actions (cancel/fail/reassign) waiting for confirmed stop of runs.
-- PRIMARY KEY on TicketId rejects a second concurrent action on the same ticket.
CREATE TABLE PendingTicketAction (
    TicketId TEXT PRIMARY KEY REFERENCES Ticket(Id),
    Action TEXT NOT NULL,
    Reason TEXT NOT NULL,
    Initiator TEXT NOT NULL,
    InitiatorAgentId TEXT NULL,
    NewAgentId TEXT NULL,
    ExpectedVersion INTEGER NOT NULL,
    RequestedAt TEXT NOT NULL
);
