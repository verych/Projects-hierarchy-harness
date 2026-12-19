using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class ScheduleRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IScheduleData
{
    private const string Columns =
        "Id, TeamId, TargetAgentId, TicketId, CreatedByAgentId, CreatedByUser, Name, Kind, CronExpression, IntervalSeconds, AnchorUtc, " +
        "TimeZoneId, PayloadJson, State, NextDueUtc, LastScheduledForUtc, MissedRunPolicy, OverlapPolicy, MaxLatenessSeconds, ExpiresAtUtc, " +
        "MaxChecks, ChecksDone, WatchStateJson, CreatedAtUtc, UpdatedAtUtc, Version";

    public void Insert(Schedule x) => Exec(
        $"INSERT INTO Schedule ({Columns}) VALUES ($id, $team, $target, $ticket, $byAgent, $byUser, $name, $kind, $cron, $interval, $anchor, " +
        "$tz, $payload, $state, $next, $last, $missed, $overlap, $late, $expires, $maxChecks, $checks, $watch, $at, $updated, $v)", Args(x, x.Version));

    public void Update(Schedule x, long expectedVersion)
    {
        if (Exec("UPDATE Schedule SET Name = $name, State = $state, NextDueUtc = $next, LastScheduledForUtc = $last, ChecksDone = $checks, " +
                 "WatchStateJson = $watch, UpdatedAtUtc = $updated, Version = $v WHERE Id = $id AND Version = $expected",
                [.. Args(x, x.Version), ("$expected", expectedVersion)]) != 1)
            throw new ConcurrencyException($"Расписание {x.Id} изменено параллельно.");
    }

    public Schedule? Get(Guid id) => One($"SELECT {Columns} FROM Schedule WHERE Id = $id", Map, ("$id", id));

    public IReadOnlyList<Schedule> ListDue(DateTime now, int limit) => Query(
        $"SELECT {Columns} FROM Schedule WHERE State = 'Active' AND NextDueUtc IS NOT NULL AND NextDueUtc <= $now ORDER BY NextDueUtc LIMIT $lim",
        Map, ("$now", now), ("$lim", limit));

    public IReadOnlyList<Schedule> ListByTeam(Guid teamId) =>
        Query($"SELECT {Columns} FROM Schedule WHERE TeamId = $t ORDER BY CreatedAtUtc", Map, ("$t", teamId));

    public IReadOnlyList<Schedule> ListActive() =>
        Query($"SELECT {Columns} FROM Schedule WHERE State IN ('Active','Paused') ORDER BY CreatedAtUtc", Map);

    public bool TryInsertRun(ScheduleRun r) => Exec(
        "INSERT OR IGNORE INTO ScheduleRun (Id, ScheduleId, ScheduledForUtc, CreatedAtUtc, StartedAtUtc, FinishedAtUtc, Status, TicketId, ErrorCode, SafeDetailsJson) " +
        "VALUES ($id, $s, $for, $at, $start, $end, $st, $ticket, $err, $details)", RunArgs(r)) == 1;

    public void UpdateRun(ScheduleRun r) => Exec(
        "UPDATE ScheduleRun SET StartedAtUtc = $start, FinishedAtUtc = $end, Status = $st, TicketId = $ticket, ErrorCode = $err, " +
        "SafeDetailsJson = $details WHERE Id = $id", RunArgs(r));

    public IReadOnlyList<ScheduleRun> ListRuns(Guid scheduleId, int limit) => Query(
        "SELECT * FROM ScheduleRun WHERE ScheduleId = $s ORDER BY ScheduledForUtc DESC LIMIT $lim", MapRun, ("$s", scheduleId), ("$lim", limit));

    public IReadOnlyList<ScheduleRun> ListRunsByStatus(ScheduleRunStatus status, int limit) => Query(
        "SELECT * FROM ScheduleRun WHERE Status = $st ORDER BY ScheduledForUtc LIMIT $lim", MapRun, ("$st", status), ("$lim", limit));

    private static (string, object?)[] Args(Schedule x, long version) =>
    [
        ("$id", x.Id), ("$team", x.TeamId), ("$target", x.TargetAgentId), ("$ticket", x.TicketId), ("$byAgent", x.CreatedByAgentId),
        ("$byUser", x.CreatedByUser), ("$name", x.Name), ("$kind", x.Kind), ("$cron", x.CronExpression), ("$interval", x.IntervalSeconds),
        ("$anchor", x.AnchorUtc), ("$tz", x.TimeZoneId), ("$payload", x.PayloadJson), ("$state", x.State), ("$next", x.NextDueUtc),
        ("$last", x.LastScheduledForUtc), ("$missed", x.MissedRunPolicy), ("$overlap", x.OverlapPolicy), ("$late", x.MaxLatenessSeconds),
        ("$expires", x.ExpiresAtUtc), ("$maxChecks", x.MaxChecks), ("$checks", x.ChecksDone), ("$watch", x.WatchStateJson),
        ("$at", x.CreatedAtUtc), ("$updated", x.UpdatedAtUtc), ("$v", version),
    ];

    private static (string, object?)[] RunArgs(ScheduleRun r) =>
    [
        ("$id", r.Id), ("$s", r.ScheduleId), ("$for", r.ScheduledForUtc), ("$at", r.CreatedAtUtc), ("$start", r.StartedAtUtc),
        ("$end", r.FinishedAtUtc), ("$st", r.Status), ("$ticket", r.TicketId), ("$err", r.ErrorCode), ("$details", r.SafeDetailsJson),
    ];

    private static Schedule Map(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), TargetAgentId = r.G("TargetAgentId"), TicketId = r.GN("TicketId"),
        CreatedByAgentId = r.GN("CreatedByAgentId"), CreatedByUser = r.B("CreatedByUser"), Name = r.S("Name"), Kind = r.E<ScheduleKind>("Kind"),
        CronExpression = r.SN("CronExpression"), IntervalSeconds = r.IsDBNull(r.GetOrdinal("IntervalSeconds")) ? null : r.I("IntervalSeconds"),
        AnchorUtc = r.TN("AnchorUtc"), TimeZoneId = r.S("TimeZoneId"), PayloadJson = r.S("PayloadJson"), State = r.E<ScheduleState>("State"),
        NextDueUtc = r.TN("NextDueUtc"), LastScheduledForUtc = r.TN("LastScheduledForUtc"), MissedRunPolicy = r.E<MissedRunPolicy>("MissedRunPolicy"),
        OverlapPolicy = r.E<OverlapPolicy>("OverlapPolicy"),
        MaxLatenessSeconds = r.IsDBNull(r.GetOrdinal("MaxLatenessSeconds")) ? null : r.I("MaxLatenessSeconds"),
        ExpiresAtUtc = r.TN("ExpiresAtUtc"), MaxChecks = r.IsDBNull(r.GetOrdinal("MaxChecks")) ? null : r.I("MaxChecks"),
        ChecksDone = r.I("ChecksDone"), WatchStateJson = r.SN("WatchStateJson"), CreatedAtUtc = r.T("CreatedAtUtc"),
        UpdatedAtUtc = r.T("UpdatedAtUtc"), Version = r.L("Version"),
    };

    private static ScheduleRun MapRun(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), ScheduleId = r.G("ScheduleId"), ScheduledForUtc = r.T("ScheduledForUtc"), CreatedAtUtc = r.T("CreatedAtUtc"),
        StartedAtUtc = r.TN("StartedAtUtc"), FinishedAtUtc = r.TN("FinishedAtUtc"), Status = r.E<ScheduleRunStatus>("Status"),
        TicketId = r.GN("TicketId"), ErrorCode = r.SN("ErrorCode"), SafeDetailsJson = r.SN("SafeDetailsJson"),
    };
}
