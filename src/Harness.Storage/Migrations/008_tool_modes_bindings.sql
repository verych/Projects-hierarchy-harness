-- Evidence of a verified tool boundary per provider profile, mode and transport (plan 17.3).
-- One current row per combination; a version or configuration change makes the fingerprint differ.
CREATE TABLE ToolModeEvidence (
    ProviderId TEXT NOT NULL,
    ProfileKey TEXT NOT NULL,
    Mode TEXT NOT NULL,
    Transport TEXT NOT NULL,
    Status TEXT NOT NULL,
    CliVersion TEXT NULL,
    OsBuild TEXT NOT NULL,
    Fingerprint TEXT NOT NULL,
    ObservedToolsJson TEXT NOT NULL,
    ChecksJson TEXT NOT NULL,
    CheckedAt TEXT NOT NULL,
    PRIMARY KEY (ProviderId, ProfileKey, Mode, Transport)
);

-- Trusted per-run binding of the MCP bridge (plan 16.3). The one-time nonce itself is never stored,
-- only its hash; a revoked binding never becomes active again.
CREATE TABLE BrokerRunBinding (
    Id TEXT PRIMARY KEY,
    RunId TEXT NOT NULL REFERENCES AgentRun(Id),
    AgentId TEXT NOT NULL,
    TicketId TEXT NOT NULL,
    AssignmentEpoch INTEGER NOT NULL,
    PolicyVersion INTEGER NOT NULL,
    ProviderSessionId TEXT NULL,
    ToolsJson TEXT NOT NULL,
    NonceHash TEXT NOT NULL,
    State TEXT NOT NULL,
    CreatedAt TEXT NOT NULL,
    ExpiresAt TEXT NOT NULL,
    ConnectedAt TEXT NULL,
    RevokedAt TEXT NULL,
    RevokeReason TEXT NULL
);
CREATE INDEX IX_BrokerRunBinding_Run ON BrokerRunBinding(RunId);
CREATE INDEX IX_BrokerRunBinding_State ON BrokerRunBinding(State);
