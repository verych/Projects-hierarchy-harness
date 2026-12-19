using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class TicketRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), ITicketData
{
    public Ticket? Get(Guid id) => One("SELECT * FROM Ticket WHERE Id = $id", Map, ("$id", id));

    public IReadOnlyList<Ticket> ListByTeam(Guid teamId) =>
        Query("SELECT * FROM Ticket WHERE TeamId = $t ORDER BY CreatedAt", Map, ("$t", teamId));

    public IReadOnlyList<Ticket> ListByAssignee(Guid agentId) =>
        Query("SELECT * FROM Ticket WHERE AssignedToAgentId = $a ORDER BY CreatedAt", Map, ("$a", agentId));

    public IReadOnlyList<Ticket> ListChildren(Guid parentTicketId) =>
        Query("SELECT * FROM Ticket WHERE ParentTicketId = $p ORDER BY CreatedAt", Map, ("$p", parentTicketId));

    public IReadOnlyList<Ticket> ListCreatedBy(Guid agentId) =>
        Query("SELECT * FROM Ticket WHERE CreatedByAgentId = $a ORDER BY CreatedAt", Map, ("$a", agentId));

    public void Insert(Ticket t) => Exec(
        "INSERT INTO Ticket (Id, TeamId, ParentTicketId, RootTicketId, Origin, CreatedByAgentId, AssignedToAgentId, Title, " +
        "Description, AcceptanceCriteria, Priority, Status, CreatedAt, UpdatedAt, CompletedAt, CorrelationId, Version, " +
        "AssignmentEpoch, BlockReason, ResumeStatus, RetryOfTicketId, ResultText) VALUES ($id, $team, $parent, $root, $origin, " +
        "$by, $to, $title, $desc, $ac, $prio, $st, $cat, $uat, $done, $corr, $v, $epoch, $block, $resume, $retry, $result)",
        Args(t));

    public void Update(Ticket t, long expectedVersion)
    {
        var n = Exec(
            "UPDATE Ticket SET AssignedToAgentId = $to, Title = $title, Description = $desc, AcceptanceCriteria = $ac, " +
            "Priority = $prio, Status = $st, UpdatedAt = $uat, CompletedAt = $done, Version = $v, AssignmentEpoch = $epoch, " +
            "BlockReason = $block, ResumeStatus = $resume, ResultText = $result WHERE Id = $id AND Version = $expected",
            [.. Args(t), ("$expected", expectedVersion)]);
        if (n != 1)
            throw new ConcurrencyException($"Тикет {t.Id} изменён параллельно (ожидалась версия {expectedVersion}).");
    }

    public void InsertAssignment(TicketAssignment a) => Exec(
        "INSERT INTO TicketAssignmentHistory (TicketId, AssignmentEpoch, OldAgentId, NewAgentId, Reason, Initiator, HandoffJson, At) " +
        "VALUES ($t, $e, $old, $new, $reason, $init, $handoff, $at)",
        ("$t", a.TicketId), ("$e", a.AssignmentEpoch), ("$old", a.OldAgentId), ("$new", a.NewAgentId), ("$reason", a.Reason),
        ("$init", a.Initiator), ("$handoff", a.HandoffJson), ("$at", a.At));

    public IReadOnlyList<TicketAssignment> ListAssignments(Guid ticketId) => Query(
        "SELECT * FROM TicketAssignmentHistory WHERE TicketId = $t ORDER BY AssignmentEpoch",
        r => new TicketAssignment(r.G("TicketId"), r.L("AssignmentEpoch"), r.GN("OldAgentId"), r.G("NewAgentId"),
            r.S("Reason"), r.S("Initiator"), r.SN("HandoffJson"), r.T("At")), ("$t", ticketId));

    public void InsertDependency(TicketDependency d) => Exec(
        "INSERT INTO TicketDependency (TicketId, DependsOnTicketId, IsRequired) VALUES ($t, $d, $r)",
        ("$t", d.TicketId), ("$d", d.DependsOnTicketId), ("$r", d.IsRequired));

    public IReadOnlyList<TicketDependency> ListDependencies(Guid ticketId) =>
        Query("SELECT * FROM TicketDependency WHERE TicketId = $t", MapDep, ("$t", ticketId));

    public IReadOnlyList<TicketDependency> ListDependents(Guid dependsOnTicketId) =>
        Query("SELECT * FROM TicketDependency WHERE DependsOnTicketId = $t", MapDep, ("$t", dependsOnTicketId));

    public RootBudget? GetBudget(Guid rootTicketId) => One("SELECT * FROM RootBudget WHERE RootTicketId = $t", r => new RootBudget
    {
        RootTicketId = r.G("RootTicketId"), MaxRuns = r.I("MaxRuns"), MaxTickets = r.I("MaxTickets"),
        MaxRetries = r.I("MaxRetries"), Deadline = r.TN("Deadline"), UsedRuns = r.I("UsedRuns"),
        UsedTickets = r.I("UsedTickets"), UsedRetries = r.I("UsedRetries"),
    }, ("$t", rootTicketId));

    public void InsertBudget(RootBudget b) => Exec(
        "INSERT INTO RootBudget (RootTicketId, MaxRuns, MaxTickets, MaxRetries, Deadline, UsedRuns, UsedTickets, UsedRetries) " +
        "VALUES ($t, $mr, $mt, $mre, $dl, $ur, $ut, $ure)", BudgetArgs(b));

    public void UpdateBudget(RootBudget b) => Exec(
        "UPDATE RootBudget SET MaxRuns = $mr, MaxTickets = $mt, MaxRetries = $mre, Deadline = $dl, UsedRuns = $ur, " +
        "UsedTickets = $ut, UsedRetries = $ure WHERE RootTicketId = $t", BudgetArgs(b));

    public void InsertAction(PendingTicketAction a) => Exec(
        "INSERT INTO PendingTicketAction (TicketId, Action, Reason, Initiator, InitiatorAgentId, NewAgentId, ExpectedVersion, RequestedAt) " +
        "VALUES ($t, $a, $r, $i, $ia, $n, $v, $at)",
        ("$t", a.TicketId), ("$a", a.Action), ("$r", a.Reason), ("$i", a.Initiator), ("$ia", a.InitiatorAgentId),
        ("$n", a.NewAgentId), ("$v", a.ExpectedVersion), ("$at", a.RequestedAt));

    public PendingTicketAction? GetAction(Guid ticketId) =>
        One("SELECT * FROM PendingTicketAction WHERE TicketId = $t", MapAction, ("$t", ticketId));

    public IReadOnlyList<PendingTicketAction> ListActions() =>
        Query("SELECT * FROM PendingTicketAction ORDER BY RequestedAt", MapAction);

    public void DeleteAction(Guid ticketId) => Exec("DELETE FROM PendingTicketAction WHERE TicketId = $t", ("$t", ticketId));

    private static PendingTicketAction MapAction(SqliteDataReader r) => new(
        r.G("TicketId"), r.E<TicketActionKind>("Action"), r.S("Reason"), r.S("Initiator"), r.GN("InitiatorAgentId"),
        r.GN("NewAgentId"), r.L("ExpectedVersion"), r.T("RequestedAt"));

    private static (string, object?)[] BudgetArgs(RootBudget b) =>
    [
        ("$t", b.RootTicketId), ("$mr", b.MaxRuns), ("$mt", b.MaxTickets), ("$mre", b.MaxRetries), ("$dl", b.Deadline),
        ("$ur", b.UsedRuns), ("$ut", b.UsedTickets), ("$ure", b.UsedRetries),
    ];

    private static (string, object?)[] Args(Ticket t) =>
    [
        ("$id", t.Id), ("$team", t.TeamId), ("$parent", t.ParentTicketId), ("$root", t.RootTicketId), ("$origin", t.Origin),
        ("$by", t.CreatedByAgentId), ("$to", t.AssignedToAgentId), ("$title", t.Title), ("$desc", t.Description),
        ("$ac", t.AcceptanceCriteria), ("$prio", t.Priority), ("$st", t.Status), ("$cat", t.CreatedAt), ("$uat", t.UpdatedAt),
        ("$done", t.CompletedAt), ("$corr", t.CorrelationId), ("$v", t.Version), ("$epoch", t.AssignmentEpoch),
        ("$block", t.BlockReason), ("$resume", t.ResumeStatus), ("$retry", t.RetryOfTicketId), ("$result", t.ResultText),
    ];

    private static TicketDependency MapDep(SqliteDataReader r) =>
        new(r.G("TicketId"), r.G("DependsOnTicketId"), r.B("IsRequired"));

    private static Ticket Map(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), ParentTicketId = r.GN("ParentTicketId"), RootTicketId = r.G("RootTicketId"),
        Origin = r.E<TicketOrigin>("Origin"), CreatedByAgentId = r.GN("CreatedByAgentId"),
        AssignedToAgentId = r.G("AssignedToAgentId"), Title = r.S("Title"), Description = r.S("Description"),
        AcceptanceCriteria = r.S("AcceptanceCriteria"), Priority = r.I("Priority"), Status = r.E<TicketStatus>("Status"),
        CreatedAt = r.T("CreatedAt"), UpdatedAt = r.T("UpdatedAt"), CompletedAt = r.TN("CompletedAt"),
        CorrelationId = r.G("CorrelationId"), Version = r.L("Version"), AssignmentEpoch = r.L("AssignmentEpoch"),
        BlockReason = r.SN("BlockReason"), ResumeStatus = r.EN<TicketStatus>("ResumeStatus"),
        RetryOfTicketId = r.GN("RetryOfTicketId"), ResultText = r.SN("ResultText"),
    };
}
