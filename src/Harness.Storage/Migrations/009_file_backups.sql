-- Point backups of the affected files only (spec 13 section 12, plan 19). Copies live in the protected
-- application data folder; quotas are reserved in this table before any byte is copied.
CREATE TABLE FileBackup (
    Id TEXT PRIMARY KEY,
    ToolInvocationId TEXT NULL REFERENCES ToolInvocation(Id),
    RunId TEXT NULL,
    AgentId TEXT NULL,
    OriginalPath TEXT NOT NULL,
    Identity TEXT NULL,
    Version TEXT NOT NULL,
    Bytes INTEGER NOT NULL,
    StoragePath TEXT NOT NULL,
    State TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    VerifiedAt TEXT NULL,
    RetainUntil TEXT NOT NULL,
    RestoredAt TEXT NULL,
    Note TEXT NULL
);
CREATE INDEX IX_FileBackup_State ON FileBackup(State);
CREATE INDEX IX_FileBackup_Run ON FileBackup(RunId);
CREATE INDEX IX_FileBackup_Invocation ON FileBackup(ToolInvocationId);
CREATE INDEX IX_FileBackup_Path ON FileBackup(OriginalPath);
