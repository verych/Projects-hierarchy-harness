using System.Text;
using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

/// <summary>Append-only runtime events. Filtering and paging happen in SQL, never in the UI.</summary>
internal sealed class EventRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IEventData
{
    public List<RuntimeEvent> Appended { get; } = [];

    public long Append(RuntimeEvent e)
    {
        var seq = Convert.ToInt64(Scalar(
            "INSERT INTO RuntimeEvent (Id, TeamId, AgentId, TicketId, RunId, CorrelationId, TimestampUtc, Type, Severity, Detail, " +
            "Summary, SafeDetailsJson, ByUser) VALUES ($id, $team, $a, $t, $r, $corr, $ts, $type, $sev, $det, $sum, $json, $user) " +
            "RETURNING Sequence",
            ("$id", e.Id), ("$team", e.TeamId), ("$a", e.AgentId), ("$t", e.TicketId), ("$r", e.RunId),
            ("$corr", e.CorrelationId), ("$ts", e.TimestampUtc), ("$type", e.Type), ("$sev", e.Severity),
            ("$det", (int)e.Detail), ("$sum", e.Summary), ("$json", e.SafeDetailsJson), ("$user", e.ByUser)));
        Appended.Add(e with { Sequence = seq });
        return seq;
    }

    public long MaxSequence() => Convert.ToInt64(Scalar("SELECT COALESCE(MAX(Sequence), 0) FROM RuntimeEvent"));

    public IReadOnlyList<RuntimeEvent> Query(EventQuery q)
    {
        var sql = new StringBuilder("SELECT * FROM RuntimeEvent WHERE Detail <= $detail");
        var args = new List<(string, object?)> { ("$detail", (int)q.MaxDetail) };
        void Add(string clause, string name, object? value)
        {
            sql.Append(" AND ").Append(clause);
            args.Add((name, value));
        }

        if (q.TeamId is { } team) Add("TeamId = $team", "$team", team);
        if (q.AgentId is { } agent) Add("AgentId = $agent", "$agent", agent);
        // A ticket's feed covers its whole subtree: the work of a task is mostly done in subtickets.
        if (q.TicketId is { } ticket)
            Add("TicketId IN (WITH RECURSIVE Sub(Id) AS (SELECT $ticket UNION SELECT t.Id FROM Ticket t JOIN Sub ON t.ParentTicketId = Sub.Id) SELECT Id FROM Sub)",
                "$ticket", ticket);
        if (q.AfterSequence is { } after) Add("Sequence > $after", "$after", after);
        if (q.BeforeSequence is { } before) Add("Sequence < $before", "$before", before);
        if (q.FromUtc is { } from) Add("TimestampUtc >= $from", "$from", from);
        if (q.ToUtc is { } to) Add("TimestampUtc <= $to", "$to", to);
        if (q.OnlyErrors) sql.Append(" AND Severity <> 'Info'");
        if (!q.IncludeHeartbeat) sql.Append(" AND Type <> 'Heartbeat'");
        if (!string.IsNullOrWhiteSpace(q.Search)) Add("Summary LIKE $search ESCAPE '\\'", "$search", "%" + EscapeLike(q.Search) + "%");
        if (q.Types is { Count: > 0 } types)
        {
            var names = types.Select((_, i) => $"$type{i}").ToList();
            sql.Append(" AND Type IN (").Append(string.Join(", ", names)).Append(')');
            args.AddRange(types.Select((t, i) => ($"$type{i}", (object?)t)));
        }

        var limit = Math.Clamp(q.Limit, 1, 200);
        // Catch-up reads forward from the cursor; normal paging reads backwards from the newest.
        sql.Append(q.AfterSequence is not null ? " ORDER BY Sequence ASC" : " ORDER BY Sequence DESC");
        sql.Append(" LIMIT ").Append(limit);
        var rows = Query(sql.ToString(), Map, [.. args]);
        if (q.AfterSequence is null)
            rows.Reverse();
        return rows;
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static RuntimeEvent Map(SqliteDataReader r) => new()
    {
        Sequence = r.L("Sequence"), Id = r.G("Id"), TeamId = r.GN("TeamId"), AgentId = r.GN("AgentId"),
        TicketId = r.GN("TicketId"), RunId = r.GN("RunId"), CorrelationId = r.G("CorrelationId"),
        TimestampUtc = r.T("TimestampUtc"), Type = r.S("Type"), Severity = r.E<EventSeverity>("Severity"),
        Detail = (EventDetail)r.I("Detail"), Summary = r.S("Summary"), SafeDetailsJson = r.S("SafeDetailsJson"),
        ByUser = r.B("ByUser"),
    };
}
