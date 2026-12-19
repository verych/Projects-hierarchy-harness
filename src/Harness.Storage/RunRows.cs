using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class RunRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IRunData
{
    public AgentRun? Get(Guid runId) => One("SELECT * FROM AgentRun WHERE Id = $id", Map, ("$id", runId));

    public void Insert(AgentRun r) => Exec(
        "INSERT INTO AgentRun (Id, AgentId, TeamId, TicketId, AssignmentEpoch, Status, WaitReason, ConfigVersion, " +
        "ConfigSnapshotJson, PreviousRunId, Turns, CreatedAt, StartedAt, FinishedAt, LastProgressAt, NextAttemptAt, Error, " +
        "PotentiallyActive) VALUES ($id, $a, $team, $t, $e, $st, $wait, $cv, $snap, $prev, $turns, $cat, $sat, $fat, $lp, " +
        "$next, $err, $pa)", Args(r));

    public void Update(AgentRun r) => Exec(
        "UPDATE AgentRun SET Status = $st, WaitReason = $wait, Turns = $turns, StartedAt = $sat, FinishedAt = $fat, " +
        "LastProgressAt = $lp, NextAttemptAt = $next, Error = $err, PotentiallyActive = $pa WHERE Id = $id", Args(r));

    public IReadOnlyList<AgentRun> ListNonTerminal() => Query(
        "SELECT * FROM AgentRun WHERE Status NOT IN ('Completed','Failed','Cancelled','Interrupted') ORDER BY CreatedAt", Map);

    public IReadOnlyList<AgentRun> ListByStatus(string status, int limit) => Query(
        "SELECT * FROM AgentRun WHERE Status = $st ORDER BY CreatedAt DESC LIMIT $lim", Map, ("$st", status), ("$lim", limit));

    public IReadOnlyList<AgentRun> ListByAgent(Guid agentId, int limit) => Query(
        "SELECT * FROM AgentRun WHERE AgentId = $a ORDER BY CreatedAt DESC LIMIT $lim", Map, ("$a", agentId), ("$lim", limit));

    public IReadOnlyList<AgentRun> ListByTicket(Guid ticketId) =>
        Query("SELECT * FROM AgentRun WHERE TicketId = $t ORDER BY CreatedAt", Map, ("$t", ticketId));

    public bool TryAcquireExecution(Guid agentId, Guid runId, DateTime now)
    {
        var owner = GetExecutionOwner(agentId);
        if (owner == runId)
            return true;
        if (owner is not null)
            return false;
        Exec("INSERT INTO ExecutionLock (AgentId, RunId, AcquiredAt) VALUES ($a, $r, $at)", ("$a", agentId), ("$r", runId), ("$at", now));
        return true;
    }

    public void ReleaseExecution(Guid agentId, Guid runId) =>
        Exec("DELETE FROM ExecutionLock WHERE AgentId = $a AND RunId = $r", ("$a", agentId), ("$r", runId));

    public Guid? GetExecutionOwner(Guid agentId)
    {
        var v = Scalar("SELECT RunId FROM ExecutionLock WHERE AgentId = $a", ("$a", agentId));
        return v is string s ? Guid.Parse(s) : null;
    }

    public AgentSession? GetSession(Guid sessionId) => One("SELECT * FROM AgentSession WHERE Id = $id", MapSession, ("$id", sessionId));

    public AgentSession? FindActiveSession(Guid agentId, string providerId, Guid? profileId, string modelKey, Guid? rootTicketId) => One(
        "SELECT * FROM AgentSession WHERE AgentId = $a AND ProviderId = $p AND ProfileId IS $prof AND ModelKey = $m " +
        "AND RootTicketId IS $root AND State = 'Active' ORDER BY UpdatedAt DESC LIMIT 1",
        MapSession, ("$a", agentId), ("$p", providerId), ("$prof", profileId), ("$m", modelKey), ("$root", rootTicketId));

    public IReadOnlyList<AgentSession> ListSessions(Guid agentId) =>
        Query("SELECT * FROM AgentSession WHERE AgentId = $a ORDER BY CreatedAt", MapSession, ("$a", agentId));

    public void InsertSession(AgentSession s) => Exec(
        "INSERT INTO AgentSession (Id, AgentId, ProviderId, ProfileId, ModelKey, RootTicketId, ProviderSessionId, LastSentEntryId, State, CreatedAt, UpdatedAt) " +
        "VALUES ($id, $a, $p, $prof, $m, $root, $ps, $last, $st, $cat, $uat)",
        ("$id", s.Id), ("$a", s.AgentId), ("$p", s.ProviderId), ("$prof", s.ProfileId), ("$m", s.ModelKey), ("$root", s.RootTicketId),
        ("$ps", s.ProviderSessionId), ("$last", s.LastSentEntryId), ("$st", s.State), ("$cat", s.CreatedAt), ("$uat", s.UpdatedAt));

    public void UpdateSession(AgentSession s) => Exec(
        "UPDATE AgentSession SET ProviderSessionId = $ps, LastSentEntryId = $last, State = $st, UpdatedAt = $uat WHERE Id = $id",
        ("$id", s.Id), ("$ps", s.ProviderSessionId), ("$last", s.LastSentEntryId), ("$st", s.State), ("$uat", s.UpdatedAt));

    public void InsertFailure(FailureRecord f) => Exec(
        "INSERT INTO FailureRecord (Id, AgentId, TicketId, RunId, Kind, OccurredAt, Evidence, LastProgressAt, RetryAfter, " +
        "RecoveryOptionsJson) VALUES ($id, $a, $t, $r, $k, $at, $ev, $lp, $ra, $opts)",
        ("$id", f.Id), ("$a", f.AgentId), ("$t", f.TicketId), ("$r", f.RunId), ("$k", f.Kind), ("$at", f.OccurredAt),
        ("$ev", f.Evidence), ("$lp", f.LastProgressAt), ("$ra", f.RetryAfter), ("$opts", Db.ToJson(f.RecoveryOptions)));

    public IReadOnlyList<FailureRecord> ListFailures(Guid? agentId, Guid? ticketId, int limit) => Query(
        "SELECT * FROM FailureRecord WHERE ($a IS NULL OR AgentId = $a) AND ($t IS NULL OR TicketId = $t) " +
        "ORDER BY OccurredAt DESC LIMIT $lim",
        r => new FailureRecord
        {
            Id = r.G("Id"), AgentId = r.G("AgentId"), TicketId = r.GN("TicketId"), RunId = r.GN("RunId"),
            Kind = r.E<FailureKind>("Kind"), OccurredAt = r.T("OccurredAt"), Evidence = r.S("Evidence"),
            LastProgressAt = r.TN("LastProgressAt"), RetryAfter = r.TN("RetryAfter"),
            RecoveryOptions = Db.FromJson<List<string>>(r.S("RecoveryOptionsJson")),
        },
        ("$a", agentId), ("$t", ticketId), ("$lim", limit));

    public IReadOnlyList<PauseScope> ListActivePauses() => Query(
        "SELECT * FROM PauseScope WHERE IsActive = 1",
        r => new PauseScope(r.G("Id"), r.E<PauseScopeKind>("Kind"), r.G("ScopeId"), r.T("CreatedAt"), r.B("IsActive")));

    public void InsertPause(PauseScope p) => Exec(
        "INSERT INTO PauseScope (Id, Kind, ScopeId, CreatedAt, IsActive) VALUES ($id, $k, $s, $at, $act)",
        ("$id", p.Id), ("$k", p.Kind), ("$s", p.ScopeId), ("$at", p.CreatedAt), ("$act", p.IsActive));

    public void DeactivatePause(Guid pauseId) => Exec("UPDATE PauseScope SET IsActive = 0 WHERE Id = $id", ("$id", pauseId));

    private static (string, object?)[] Args(AgentRun r) =>
    [
        ("$id", r.Id), ("$a", r.AgentId), ("$team", r.TeamId), ("$t", r.TicketId), ("$e", r.AssignmentEpoch), ("$st", r.Status),
        ("$wait", r.WaitReason), ("$cv", r.ConfigVersion), ("$snap", r.ConfigSnapshotJson), ("$prev", r.PreviousRunId),
        ("$turns", r.Turns), ("$cat", r.CreatedAt), ("$sat", r.StartedAt), ("$fat", r.FinishedAt), ("$lp", r.LastProgressAt),
        ("$next", r.NextAttemptAt), ("$err", r.Error), ("$pa", r.PotentiallyActive),
    ];

    private static AgentRun Map(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), AgentId = r.G("AgentId"), TeamId = r.G("TeamId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), Status = r.E<RunStatus>("Status"), WaitReason = r.SN("WaitReason"),
        ConfigVersion = r.L("ConfigVersion"), ConfigSnapshotJson = r.S("ConfigSnapshotJson"), PreviousRunId = r.GN("PreviousRunId"),
        Turns = r.I("Turns"), CreatedAt = r.T("CreatedAt"), StartedAt = r.TN("StartedAt"), FinishedAt = r.TN("FinishedAt"),
        LastProgressAt = r.TN("LastProgressAt"), NextAttemptAt = r.TN("NextAttemptAt"), Error = r.SN("Error"),
        PotentiallyActive = r.B("PotentiallyActive"),
    };

    private static AgentSession MapSession(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), AgentId = r.G("AgentId"), ProviderId = r.S("ProviderId"), ProfileId = r.GN("ProfileId"),
        ModelKey = r.S("ModelKey"), RootTicketId = r.GN("RootTicketId"), ProviderSessionId = r.SN("ProviderSessionId"), LastSentEntryId = r.L("LastSentEntryId"), State = r.S("State"),
        CreatedAt = r.T("CreatedAt"), UpdatedAt = r.T("UpdatedAt"),
    };
}
