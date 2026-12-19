using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class MessageRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IMessageData
{
    public void Insert(TicketMessage m) => Exec(
        "INSERT INTO TicketMessage (Id, TeamId, TicketId, AssignmentEpoch, SenderKind, SenderAgentId, RecipientKind, " +
        "RecipientAgentId, Kind, Body, CreatedAt) VALUES ($id, $team, $t, $e, $sk, $sa, $rk, $ra, $kind, $body, $at)",
        ("$id", m.Id), ("$team", m.TeamId), ("$t", m.TicketId), ("$e", m.AssignmentEpoch), ("$sk", m.SenderKind),
        ("$sa", m.SenderAgentId), ("$rk", m.RecipientKind), ("$ra", m.RecipientAgentId), ("$kind", m.Kind),
        ("$body", m.Body), ("$at", m.CreatedAt));

    public TicketMessage? Get(Guid id) => One("SELECT * FROM TicketMessage WHERE Id = $id", Map, ("$id", id));

    public IReadOnlyList<TicketMessage> ListByTicket(Guid ticketId) =>
        Query("SELECT * FROM TicketMessage WHERE TicketId = $t ORDER BY CreatedAt, rowid", Map, ("$t", ticketId));

    public void InsertPending(PendingMessage p) => Exec(
        "INSERT INTO PendingMessage (Id, RecipientAgentId, TicketId, AssignmentEpoch, MessageId, DeliveryState, NextAttemptAt, CreatedAt) " +
        "VALUES ($id, $to, $t, $e, $m, $st, $next, $at)",
        ("$id", p.Id), ("$to", p.RecipientAgentId), ("$t", p.TicketId), ("$e", p.AssignmentEpoch), ("$m", p.MessageId),
        ("$st", p.State), ("$next", p.NextAttemptAt), ("$at", p.CreatedAt));

    public IReadOnlyList<PendingMessage> ListReady(DateTime now, int limit) => Query(
        "SELECT * FROM PendingMessage WHERE DeliveryState = 'Pending' AND NextAttemptAt <= $now ORDER BY CreatedAt, rowid LIMIT $lim",
        MapPending, ("$now", now), ("$lim", limit));

    public IReadOnlyList<PendingMessage> ListPendingFor(Guid agentId) => Query(
        "SELECT * FROM PendingMessage WHERE DeliveryState = 'Pending' AND RecipientAgentId = $a ORDER BY CreatedAt, rowid",
        MapPending, ("$a", agentId));

    public void SetPendingState(Guid pendingId, DeliveryState state) =>
        Exec("UPDATE PendingMessage SET DeliveryState = $st WHERE Id = $id", ("$id", pendingId), ("$st", state));

    public ProcessedCommand? GetProcessed(string authorKey, string commandId) => One(
        "SELECT * FROM ProcessedCommand WHERE AuthorKey = $a AND CommandId = $c",
        r => new ProcessedCommand(r.S("AuthorKey"), r.S("CommandId"), r.S("PayloadHash"), r.S("ResultJson"), r.T("At")),
        ("$a", authorKey), ("$c", commandId));

    public void InsertProcessed(ProcessedCommand p) => Exec(
        "INSERT INTO ProcessedCommand (AuthorKey, CommandId, PayloadHash, ResultJson, At) VALUES ($a, $c, $h, $r, $at)",
        ("$a", p.AuthorKey), ("$c", p.CommandId), ("$h", p.PayloadHash), ("$r", p.ResultJson), ("$at", p.At));

    public void ReplaceProcessed(ProcessedCommand p) => Exec(
        "INSERT INTO ProcessedCommand (AuthorKey, CommandId, PayloadHash, ResultJson, At) VALUES ($a, $c, $h, $r, $at) " +
        "ON CONFLICT (AuthorKey, CommandId) DO UPDATE SET PayloadHash = excluded.PayloadHash, ResultJson = excluded.ResultJson, At = excluded.At",
        ("$a", p.AuthorKey), ("$c", p.CommandId), ("$h", p.PayloadHash), ("$r", p.ResultJson), ("$at", p.At));

    private static TicketMessage Map(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), TicketId = r.G("TicketId"), AssignmentEpoch = r.L("AssignmentEpoch"),
        SenderKind = r.E<PartyKind>("SenderKind"), SenderAgentId = r.GN("SenderAgentId"),
        RecipientKind = r.E<PartyKind>("RecipientKind"), RecipientAgentId = r.GN("RecipientAgentId"),
        Kind = r.E<MessageKind>("Kind"), Body = r.S("Body"), CreatedAt = r.T("CreatedAt"),
    };

    private static PendingMessage MapPending(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), RecipientAgentId = r.G("RecipientAgentId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), MessageId = r.G("MessageId"), State = r.E<DeliveryState>("DeliveryState"),
        NextAttemptAt = r.T("NextAttemptAt"), CreatedAt = r.T("CreatedAt"),
    };
}
