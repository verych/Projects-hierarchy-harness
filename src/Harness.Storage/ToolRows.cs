using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class ToolRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IToolData
{
    public void InsertInvocation(ToolInvocation t) => Exec(
        "INSERT INTO ToolInvocation (Id, RunId, AgentId, TicketId, AssignmentEpoch, Tool, SafeArgsJson, ArgsHash, State, " +
        "ResultSummary, ResultTruncated, CreatedAt, FinishedAt, CommandId, RequestHash, PolicyVersion, ApprovalId, ArgumentsJson, OutcomeJson, " +
        "ErrorCode, Target, BeforeVersion, AfterVersion, EffectJson, BackupId) " +
        "VALUES ($id, $r, $a, $t, $e, $tool, $args, $hash, $st, $res, $trunc, $at, $fin, $cmd, $req, $policy, $approval, $payload, $outcome, " +
        "$code, $target, $before, $after, $effect, $backup)", InvocationArgs(t));

    public void UpdateInvocation(ToolInvocation t) => Exec(
        "UPDATE ToolInvocation SET State = $st, ResultSummary = $res, ResultTruncated = $trunc, FinishedAt = $fin, " +
        "ApprovalId = $approval, OutcomeJson = $outcome, ErrorCode = $code, Target = $target, BeforeVersion = $before, " +
        "AfterVersion = $after, EffectJson = $effect, BackupId = $backup WHERE Id = $id",
        InvocationArgs(t));

    public ToolInvocation? GetInvocation(Guid id) => One("SELECT * FROM ToolInvocation WHERE Id = $id", MapInvocation, ("$id", id));

    public ToolInvocation? FindInvocation(Guid runId, string commandId) => One(
        "SELECT * FROM ToolInvocation WHERE RunId = $r AND CommandId = $cmd", MapInvocation, ("$r", runId), ("$cmd", commandId));

    public IReadOnlyList<ToolInvocation> ListWaitingInvocations(Guid runId) => Query(
        "SELECT * FROM ToolInvocation WHERE RunId = $r AND State = 'WaitingApproval' ORDER BY CreatedAt", MapInvocation, ("$r", runId));

    public bool HasUnknownInvocations(Guid runId) => Convert.ToInt64(Scalar(
        "SELECT EXISTS(SELECT 1 FROM ToolInvocation WHERE RunId = $r AND State = 'OutcomeUnknown')", ("$r", runId))) != 0;

    public IReadOnlyList<ToolInvocation> ListInvocations(Guid? agentId, Guid? runId, int limit) => Query(
        "SELECT * FROM ToolInvocation WHERE ($a IS NULL OR AgentId = $a) AND ($r IS NULL OR RunId = $r) " +
        "ORDER BY CreatedAt DESC LIMIT $lim", MapInvocation, ("$a", agentId), ("$r", runId), ("$lim", limit));

    public IReadOnlyList<ToolInvocation> ListInvocationsByTicket(Guid ticketId, long assignmentEpoch, int limit) => Query(
        "SELECT * FROM ToolInvocation WHERE TicketId = $t AND AssignmentEpoch = $e ORDER BY CreatedAt DESC LIMIT $lim",
        MapInvocation, ("$t", ticketId), ("$e", assignmentEpoch), ("$lim", limit));

    public IReadOnlyList<ToolInvocation> ListUnfinishedInvocations() =>
        Query("SELECT * FROM ToolInvocation WHERE State IN ('Pending','Running','WaitingApproval')", MapInvocation);

    public void InsertApproval(Approval a) => Exec(
        "INSERT INTO Approval (Id, AgentId, RunId, TicketId, AssignmentEpoch, Tool, ArgsHash, Description, Preview, State, " +
        "CreatedAt, ExpiresAt, DecidedAt, ToolInvocationId) VALUES ($id, $a, $r, $t, $e, $tool, $hash, $desc, $prev, $st, $at, $exp, $dec, $invocation)",
        ApprovalArgs(a));

    public void UpdateApproval(Approval a) =>
        Exec("UPDATE Approval SET State = $st, DecidedAt = $dec WHERE Id = $id", ApprovalArgs(a));

    public Approval? GetApproval(Guid id) => One("SELECT * FROM Approval WHERE Id = $id", MapApproval, ("$id", id));

    public IReadOnlyList<Approval> ListPendingApprovals() =>
        Query("SELECT * FROM Approval WHERE State = 'Pending' ORDER BY CreatedAt", MapApproval);

    public Approval? FindApproval(Guid runId, string argsHash) => One(
        "SELECT * FROM Approval WHERE RunId = $r AND ArgsHash = $h ORDER BY CreatedAt DESC LIMIT 1",
        MapApproval, ("$r", runId), ("$h", argsHash));

    public void InsertArtifact(Artifact a) => Exec(
        "INSERT INTO Artifact (Id, TeamId, OwnerAgentId, TicketId, Name, Kind, Content, SourcePath, Sha256, Version, CreatedAt) " +
        "VALUES ($id, $team, $o, $t, $n, $k, $c, $src, $sha, $v, $at)",
        ("$id", a.Id), ("$team", a.TeamId), ("$o", a.OwnerAgentId), ("$t", a.TicketId), ("$n", a.Name), ("$k", a.Kind),
        ("$c", a.Content), ("$src", a.SourcePath), ("$sha", a.Sha256), ("$v", a.Version), ("$at", a.CreatedAt));

    public Artifact? GetArtifact(Guid id) => One("SELECT * FROM Artifact WHERE Id = $id", MapArtifact, ("$id", id));

    public IReadOnlyList<Artifact> ListArtifactsByTicket(Guid ticketId) =>
        Query("SELECT * FROM Artifact WHERE TicketId = $t ORDER BY CreatedAt", MapArtifact, ("$t", ticketId));

    public void InsertGrant(ArtifactGrant g) => Exec(
        "INSERT OR IGNORE INTO ArtifactGrant (ArtifactId, RecipientAgentId, TicketId, Reason, GrantedByAgentId, At) " +
        "VALUES ($a, $r, $t, $reason, $by, $at)",
        ("$a", g.ArtifactId), ("$r", g.RecipientAgentId), ("$t", g.TicketId), ("$reason", g.Reason),
        ("$by", g.GrantedByAgentId), ("$at", g.At));

    public bool HasGrant(Guid artifactId, Guid recipientAgentId) => Convert.ToInt64(Scalar(
        "SELECT COUNT(*) FROM ArtifactGrant WHERE ArtifactId = $a AND RecipientAgentId = $r",
        ("$a", artifactId), ("$r", recipientAgentId))) > 0;

    public IReadOnlyList<Artifact> ListGrantedTo(Guid agentId) => Query(
        "SELECT a.* FROM Artifact a JOIN ArtifactGrant g ON g.ArtifactId = a.Id WHERE g.RecipientAgentId = $r ORDER BY a.CreatedAt",
        MapArtifact, ("$r", agentId));

    public void InsertBackup(FileBackup b) => Exec(
        "INSERT INTO FileBackup (Id, ToolInvocationId, RunId, AgentId, OriginalPath, Identity, Version, Bytes, StoragePath, State, " +
        "CreatedAt, VerifiedAt, RetainUntil, RestoredAt, Note) VALUES ($id, $inv, $run, $agent, $path, $identity, $version, $bytes, " +
        "$storage, $state, $at, $verified, $retain, $restored, $note)", BackupArgs(b));

    public void UpdateBackup(FileBackup b) => Exec(
        "UPDATE FileBackup SET State = $state, VerifiedAt = $verified, RetainUntil = $retain, RestoredAt = $restored, Note = $note, " +
        "Version = $version, Identity = $identity WHERE Id = $id",
        BackupArgs(b));

    public FileBackup? GetBackup(Guid id) => One("SELECT * FROM FileBackup WHERE Id = $id", MapBackup, ("$id", id));

    public IReadOnlyList<FileBackup> ListBackups(Guid? runId, string? originalPath, int limit) => Query(
        "SELECT * FROM FileBackup WHERE ($r IS NULL OR RunId = $r) AND ($p IS NULL OR OriginalPath = $p COLLATE NOCASE) " +
        "ORDER BY CreatedAt DESC LIMIT $lim", MapBackup, ("$r", runId), ("$p", originalPath), ("$lim", limit));

    public long BackupBytes(Guid? runId) => Convert.ToInt64(Scalar(
        "SELECT COALESCE(SUM(Bytes), 0) FROM FileBackup WHERE State IN ('Reserved','Active') AND ($r IS NULL OR RunId = $r)", ("$r", runId)));

    public IReadOnlyList<FileBackup> ListBackupsDue(DateTime now, int limit) => Query(
        "SELECT * FROM FileBackup WHERE State IN ('Active','Restored','Failed') AND RetainUntil < $now ORDER BY RetainUntil LIMIT $lim",
        MapBackup, ("$now", now), ("$lim", limit));

    private static (string, object?)[] BackupArgs(FileBackup b) =>
    [
        ("$id", b.Id), ("$inv", b.ToolInvocationId), ("$run", b.RunId), ("$agent", b.AgentId), ("$path", b.OriginalPath),
        ("$identity", b.Identity), ("$version", b.Version), ("$bytes", b.Bytes), ("$storage", b.StoragePath), ("$state", b.State),
        ("$at", b.CreatedAt), ("$verified", b.VerifiedAt), ("$retain", b.RetainUntil), ("$restored", b.RestoredAt), ("$note", b.Note),
    ];

    private static FileBackup MapBackup(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), ToolInvocationId = r.GN("ToolInvocationId"), RunId = r.GN("RunId"), AgentId = r.GN("AgentId"),
        OriginalPath = r.S("OriginalPath"), Identity = r.SN("Identity"), Version = r.S("Version"), Bytes = r.L("Bytes"),
        StoragePath = r.S("StoragePath"), State = r.S("State"), CreatedAt = r.T("CreatedAt"), VerifiedAt = r.TN("VerifiedAt"),
        RetainUntil = r.T("RetainUntil"), RestoredAt = r.TN("RestoredAt"), Note = r.SN("Note"),
    };

    private static (string, object?)[] InvocationArgs(ToolInvocation t) =>
    [
        ("$id", t.Id), ("$r", t.RunId), ("$a", t.AgentId), ("$t", t.TicketId), ("$e", t.AssignmentEpoch), ("$tool", t.Tool),
        ("$args", t.SafeArgsJson), ("$hash", t.ArgsHash), ("$st", t.State), ("$res", t.ResultSummary),
        ("$trunc", t.ResultTruncated), ("$at", t.CreatedAt), ("$fin", t.FinishedAt),
        ("$cmd", t.CommandId), ("$req", t.RequestHash), ("$policy", t.PolicyVersion), ("$approval", t.ApprovalId),
        ("$payload", t.ArgumentsJson), ("$outcome", t.OutcomeJson), ("$code", t.ErrorCode), ("$target", t.Target),
        ("$before", t.BeforeVersion), ("$after", t.AfterVersion), ("$effect", t.EffectJson), ("$backup", t.BackupId),
    ];

    private static (string, object?)[] ApprovalArgs(Approval a) =>
    [
        ("$id", a.Id), ("$a", a.AgentId), ("$r", a.RunId), ("$t", a.TicketId), ("$e", a.AssignmentEpoch), ("$tool", a.Tool),
        ("$hash", a.ArgsHash), ("$desc", a.Description), ("$prev", a.Preview), ("$st", a.State), ("$at", a.CreatedAt),
        ("$exp", a.ExpiresAt), ("$dec", a.DecidedAt),
        ("$invocation", a.ToolInvocationId),
    ];

    private static ToolInvocation MapInvocation(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), RunId = r.G("RunId"), AgentId = r.G("AgentId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), Tool = r.S("Tool"), SafeArgsJson = r.S("SafeArgsJson"),
        ArgsHash = r.S("ArgsHash"), State = r.E<ToolInvocationState>("State"), ResultSummary = r.SN("ResultSummary"),
        ResultTruncated = r.B("ResultTruncated"), CreatedAt = r.T("CreatedAt"), FinishedAt = r.TN("FinishedAt"),
        CommandId = r.SN("CommandId"), RequestHash = r.SN("RequestHash"),
        PolicyVersion = r.IsDBNull(r.GetOrdinal("PolicyVersion")) ? null : r.L("PolicyVersion"),
        ApprovalId = r.SN("ApprovalId") is { } approval ? Guid.Parse(approval) : null,
        ArgumentsJson = r.SN("ArgumentsJson"), OutcomeJson = r.SN("OutcomeJson"), ErrorCode = r.SN("ErrorCode"),
        Target = r.SN("Target"), BeforeVersion = r.SN("BeforeVersion"), AfterVersion = r.SN("AfterVersion"),
        EffectJson = r.SN("EffectJson"), BackupId = r.GN("BackupId"),
    };

    private static Approval MapApproval(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), AgentId = r.G("AgentId"), RunId = r.G("RunId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), Tool = r.S("Tool"), ArgsHash = r.S("ArgsHash"),
        Description = r.S("Description"), Preview = r.S("Preview"), State = r.E<ApprovalState>("State"),
        CreatedAt = r.T("CreatedAt"), ExpiresAt = r.T("ExpiresAt"), DecidedAt = r.TN("DecidedAt"),
        ToolInvocationId = r.SN("ToolInvocationId") is { } invocation ? Guid.Parse(invocation) : null,
    };

    private static Artifact MapArtifact(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), OwnerAgentId = r.G("OwnerAgentId"), TicketId = r.G("TicketId"),
        Name = r.S("Name"), Kind = r.S("Kind"), Content = r.S("Content"), SourcePath = r.SN("SourcePath"),
        Sha256 = r.S("Sha256"), Version = r.I("Version"), CreatedAt = r.T("CreatedAt"),
    };
}
