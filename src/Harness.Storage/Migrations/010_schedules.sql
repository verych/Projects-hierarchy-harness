-- Schedules and resource watches (spec 11 section D6, plan 25). The unique occurrence key prevents the same
-- planned slot from being queued twice after a restart or a repeated delivery.
CREATE TABLE Schedule (
    Id TEXT PRIMARY KEY,
    TeamId TEXT NOT NULL REFERENCES Team(Id),
    TargetAgentId TEXT NOT NULL REFERENCES Agent(Id),
    TicketId TEXT NULL REFERENCES Ticket(Id),
    CreatedByAgentId TEXT NULL,
    CreatedByUser INTEGER NOT NULL,
    Name TEXT NOT NULL,
    Kind TEXT NOT NULL,
    CronExpression TEXT NULL,
    IntervalSeconds INTEGER NULL,
    AnchorUtc TEXT NULL,
    TimeZoneId TEXT NOT NULL,
    PayloadJson TEXT NOT NULL,
    State TEXT NOT NULL,
    NextDueUtc TEXT NULL,
    LastScheduledForUtc TEXT NULL,
    MissedRunPolicy TEXT NOT NULL,
    OverlapPolicy TEXT NOT NULL,
    MaxLatenessSeconds INTEGER NULL,
    ExpiresAtUtc TEXT NULL,
    MaxChecks INTEGER NULL,
    ChecksDone INTEGER NOT NULL,
    WatchStateJson TEXT NULL,
    CreatedAtUtc TEXT NOT NULL,
    UpdatedAtUtc TEXT NOT NULL,
    Version INTEGER NOT NULL
);
CREATE INDEX IX_Schedule_Due ON Schedule(State, NextDueUtc);
CREATE INDEX IX_Schedule_Target ON Schedule(TargetAgentId);

CREATE TABLE ScheduleRun (
    Id TEXT PRIMARY KEY,
    ScheduleId TEXT NOT NULL REFERENCES Schedule(Id),
    ScheduledForUtc TEXT NOT NULL,
    CreatedAtUtc TEXT NOT NULL,
    StartedAtUtc TEXT NULL,
    FinishedAtUtc TEXT NULL,
    Status TEXT NOT NULL,
    TicketId TEXT NULL,
    ErrorCode TEXT NULL,
    SafeDetailsJson TEXT NULL,
    UNIQUE (ScheduleId, ScheduledForUtc)
);
CREATE INDEX IX_ScheduleRun_Status ON ScheduleRun(Status);
CREATE INDEX IX_ScheduleRun_Schedule ON ScheduleRun(ScheduleId, ScheduledForUtc);
