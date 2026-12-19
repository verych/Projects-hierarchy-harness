-- 003: project workspaces and write leases (stage 12).

CREATE TABLE Workspace (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id),
    Name TEXT NOT NULL,
    RepositoryPath TEXT NOT NULL,
    UseWorktrees INTEGER NOT NULL,
    BaseCommit TEXT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_Workspace_Team ON Workspace(TeamId);

CREATE TABLE WorkspaceLease (
    Id TEXT PRIMARY KEY,
    WorkspaceId TEXT NOT NULL REFERENCES Workspace(Id),
    AgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NOT NULL REFERENCES Ticket(Id),
    AssignmentEpoch INTEGER NOT NULL,
    Path TEXT NOT NULL,
    Branch TEXT NULL,
    IsWorktree INTEGER NOT NULL,
    State TEXT NOT NULL,
    CreatedAt TEXT NOT NULL
);
CREATE INDEX IX_WorkspaceLease_Workspace ON WorkspaceLease(WorkspaceId, State);
CREATE INDEX IX_WorkspaceLease_Agent ON WorkspaceLease(AgentId);
-- Without worktrees only one active writer may hold the shared root of a workspace.
CREATE UNIQUE INDEX UX_WorkspaceLease_SharedWriter ON WorkspaceLease(WorkspaceId) WHERE IsWorktree = 0 AND State <> 'Released';
