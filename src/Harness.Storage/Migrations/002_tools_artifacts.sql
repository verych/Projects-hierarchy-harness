-- 002: tool journal, approvals, artifacts and explicit grants (stage 11).

CREATE TABLE ToolInvocation (
    Id TEXT PRIMARY KEY,
    RunId TEXT NOT NULL REFERENCES AgentRun(Id),
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    Tool TEXT NOT NULL,
    SafeArgsJson TEXT NOT NULL,
    ArgsHash TEXT NOT NULL,
    State TEXT NOT NULL,
    ResultSummary TEXT NULL,
    ResultTruncated INTEGER NOT NULL DEFAULT 0,
    CreatedAt TEXT NOT NULL,
    FinishedAt TEXT NULL
);
CREATE INDEX IX_ToolInvocation_Run ON ToolInvocation(RunId);
CREATE INDEX IX_ToolInvocation_Agent ON ToolInvocation(AgentId, CreatedAt);
CREATE INDEX IX_ToolInvocation_State ON ToolInvocation(State);

CREATE TABLE Approval (
    Id TEXT PRIMARY KEY,
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    RunId TEXT NOT NULL REFERENCES AgentRun(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    Tool TEXT NOT NULL,
    ArgsHash TEXT NOT NULL,
    Description TEXT NOT NULL,
    Preview TEXT NOT NULL,
    State TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    DecidedAt TEXT NULL
);
CREATE INDEX IX_Approval_State ON Approval(State);
CREATE INDEX IX_Approval_Run ON Approval(RunId, ArgsHash);

CREATE TABLE Artifact (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id),
    OwnerAgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    Name TEXT NOT NULL,
    Kind TEXT NOT NULL,
    Content TEXT NOT NULL,
    SourcePath TEXT NULL,
    Sha256 TEXT NOT NULL,
    Version INTEGER NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_Artifact_Ticket ON Artifact(TicketId);

CREATE TABLE ArtifactGrant (
    ArtifactId TEXT NOT NULL REFERENCES Artifact(Id),
    RecipientAgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    Reason TEXT NOT NULL,
    GrantedByAgentId TEXT NOT NULL REFERENCES Agent(Id),
    At TEXT NOT NULL,
    PRIMARY KEY (ArtifactId, RecipientAgentId)
);
CREATE INDEX IX_ArtifactGrant_Recipient ON ArtifactGrant(RecipientAgentId);
