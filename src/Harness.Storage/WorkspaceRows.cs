using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class WorkspaceRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IWorkspaceData
{
    public void Insert(Workspace w) => Exec(
        "INSERT INTO Workspace (Id, TeamId, Name, RepositoryPath, UseWorktrees, InPlace, WorktreeRoot, BaseCommit, CreatedAt) " +
        "VALUES ($id, $team, $n, $path, $wt, $inplace, $root, $base, $at)", Args(w));

    public void Update(Workspace w) => Exec(
        "UPDATE Workspace SET Name = $n, RepositoryPath = $path, UseWorktrees = $wt, InPlace = $inplace, WorktreeRoot = $root, BaseCommit = $base WHERE Id = $id", Args(w));

    public Workspace? Get(Guid id) => One("SELECT * FROM Workspace WHERE Id = $id", Map, ("$id", id));

    public IReadOnlyList<Workspace> ListAll() => Query("SELECT * FROM Workspace ORDER BY CreatedAt", Map);

    public IReadOnlyList<Workspace> ListByTeam(Guid teamId) =>
        Query("SELECT * FROM Workspace WHERE TeamId = $t ORDER BY CreatedAt", Map, ("$t", teamId));

    public void InsertLease(WorkspaceLease l) => Exec(
        "INSERT INTO WorkspaceLease (Id, WorkspaceId, AgentId, TicketId, AssignmentEpoch, Path, Branch, IsWorktree, State, BaseCommit, CreatedAt) " +
        "VALUES ($id, $w, $a, $t, $e, $p, $b, $wt, $st, $base, $at)", LeaseArgs(l));

    public void UpdateLease(WorkspaceLease l) => Exec("UPDATE WorkspaceLease SET State = $st WHERE Id = $id", LeaseArgs(l));

    public IReadOnlyList<WorkspaceLease> ListActiveLeases(Guid workspaceId) => Query(
        "SELECT * FROM WorkspaceLease WHERE WorkspaceId = $w AND State <> 'Released' ORDER BY CreatedAt", MapLease, ("$w", workspaceId));

    public IReadOnlyList<WorkspaceLease> ListAllActiveLeases() =>
        Query("SELECT * FROM WorkspaceLease WHERE State <> 'Released' ORDER BY CreatedAt", MapLease);

    public IReadOnlyList<WorkspaceLease> ListLeasesByAgent(Guid agentId) =>
        Query("SELECT * FROM WorkspaceLease WHERE AgentId = $a ORDER BY CreatedAt", MapLease, ("$a", agentId));

    private static (string, object?)[] Args(Workspace w) =>
    [
        ("$id", w.Id), ("$team", w.TeamId), ("$n", w.Name), ("$path", w.RepositoryPath), ("$wt", w.UseWorktrees), ("$inplace", w.InPlace),
        ("$root", w.WorktreeRoot), ("$base", w.BaseCommit), ("$at", w.CreatedAt),
    ];

    private static (string, object?)[] LeaseArgs(WorkspaceLease l) =>
    [
        ("$id", l.Id), ("$w", l.WorkspaceId), ("$a", l.AgentId), ("$t", l.TicketId), ("$e", l.AssignmentEpoch), ("$p", l.Path),
        ("$b", l.Branch), ("$wt", l.IsWorktree), ("$st", l.State), ("$base", l.BaseCommit), ("$at", l.CreatedAt),
    ];

    private static Workspace Map(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), Name = r.S("Name"), RepositoryPath = r.S("RepositoryPath"),
        UseWorktrees = r.B("UseWorktrees"), InPlace = r.B("InPlace"), WorktreeRoot = r.SN("WorktreeRoot"), BaseCommit = r.SN("BaseCommit"), CreatedAt = r.T("CreatedAt"),
    };

    private static WorkspaceLease MapLease(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), WorkspaceId = r.G("WorkspaceId"), AgentId = r.G("AgentId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), Path = r.S("Path"), Branch = r.SN("Branch"), IsWorktree = r.B("IsWorktree"),
        State = r.S("State"), BaseCommit = r.SN("BaseCommit"), CreatedAt = r.T("CreatedAt"),
    };
}
