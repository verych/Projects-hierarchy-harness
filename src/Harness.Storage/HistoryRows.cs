using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class HistoryRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IHistoryData
{
    public long Insert(AgentHistoryEntry e) => Convert.ToInt64(Scalar(
        "INSERT INTO AgentHistory (AgentId, Kind, TicketId, RunId, Content, CreatedAt) VALUES ($a, $k, $t, $r, $c, $at) RETURNING Id",
        ("$a", e.AgentId), ("$k", e.Kind), ("$t", e.TicketId), ("$r", e.RunId), ("$c", e.Content), ("$at", e.CreatedAt)));

    public IReadOnlyList<AgentHistoryEntry> List(Guid agentId, long afterId, int limit) => Query(
        "SELECT * FROM AgentHistory WHERE AgentId = $a AND Id > $after ORDER BY Id LIMIT $lim",
        r => new AgentHistoryEntry
        {
            Id = r.L("Id"), AgentId = r.G("AgentId"), Kind = r.E<HistoryKind>("Kind"), TicketId = r.GN("TicketId"),
            RunId = r.GN("RunId"), Content = r.S("Content"), CreatedAt = r.T("CreatedAt"),
        },
        ("$a", agentId), ("$after", afterId), ("$lim", limit));

    public AgentSummary? GetLatestSummary(Guid agentId) =>
        One("SELECT * FROM AgentSummary WHERE AgentId = $a ORDER BY Version DESC LIMIT 1", MapSummary, ("$a", agentId));

    public void InsertSummary(AgentSummary s) => Exec(
        "INSERT INTO AgentSummary (Id, AgentId, Version, CoversFromEntryId, CoversToEntryId, Content, IsEstimate, CreatedAt) " +
        "VALUES ($id, $a, $v, $from, $to, $c, $est, $at)",
        ("$id", s.Id), ("$a", s.AgentId), ("$v", s.Version), ("$from", s.CoversFromEntryId), ("$to", s.CoversToEntryId),
        ("$c", s.Content), ("$est", s.IsEstimate), ("$at", s.CreatedAt));

    public IReadOnlyList<AgentSummary> ListSummaries(Guid agentId) =>
        Query("SELECT * FROM AgentSummary WHERE AgentId = $a ORDER BY Version", MapSummary, ("$a", agentId));

    public AgentMemory? GetMemory(Guid agentId) => One("SELECT * FROM AgentMemory WHERE AgentId = $a",
        r => new AgentMemory(r.G("Id"), r.G("AgentId"), r.S("Content"), r.T("UpdatedAt")), ("$a", agentId));

    public void UpsertMemory(AgentMemory m) => Exec(
        "INSERT INTO AgentMemory (Id, AgentId, Content, UpdatedAt) VALUES ($id, $a, $c, $at) " +
        "ON CONFLICT(AgentId) DO UPDATE SET Content = excluded.Content, UpdatedAt = excluded.UpdatedAt",
        ("$id", m.Id), ("$a", m.AgentId), ("$c", m.Content), ("$at", m.UpdatedAt));

    private static AgentSummary MapSummary(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), AgentId = r.G("AgentId"), Version = r.I("Version"), CoversFromEntryId = r.L("CoversFromEntryId"),
        CoversToEntryId = r.L("CoversToEntryId"), Content = r.S("Content"), IsEstimate = r.B("IsEstimate"),
        CreatedAt = r.T("CreatedAt"),
    };
}
