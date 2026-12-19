using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class ToolModeRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), IToolModeData
{
    public ToolModeEvidence? GetEvidence(string providerId, Guid? profileId, ExecutionMode mode, string transport) => One(
        "SELECT * FROM ToolModeEvidence WHERE ProviderId = $p AND ProfileKey = $k AND Mode = $m AND Transport = $t",
        Map, ("$p", providerId), ("$k", Key(profileId)), ("$m", mode), ("$t", transport));

    public IReadOnlyList<ToolModeEvidence> ListEvidence(string providerId, Guid? profileId) => Query(
        "SELECT * FROM ToolModeEvidence WHERE ProviderId = $p AND ProfileKey = $k ORDER BY Mode, Transport",
        Map, ("$p", providerId), ("$k", Key(profileId)));

    public void UpsertEvidence(ToolModeEvidence e) => Exec(
        "INSERT INTO ToolModeEvidence (ProviderId, ProfileKey, Mode, Transport, Status, CliVersion, OsBuild, Fingerprint, " +
        "ObservedToolsJson, ChecksJson, CheckedAt) VALUES ($p, $k, $m, $t, $s, $v, $os, $f, $tools, $checks, $at) " +
        "ON CONFLICT(ProviderId, ProfileKey, Mode, Transport) DO UPDATE SET Status = excluded.Status, CliVersion = excluded.CliVersion, " +
        "OsBuild = excluded.OsBuild, Fingerprint = excluded.Fingerprint, ObservedToolsJson = excluded.ObservedToolsJson, " +
        "ChecksJson = excluded.ChecksJson, CheckedAt = excluded.CheckedAt",
        ("$p", e.ProviderId), ("$k", Key(e.ProfileId)), ("$m", e.Mode), ("$t", e.Transport), ("$s", e.Status),
        ("$v", e.CliVersion), ("$os", e.OsBuild), ("$f", e.Fingerprint), ("$tools", Db.ToJson(e.ObservedTools)),
        ("$checks", Db.ToJson(e.Checks)), ("$at", e.CheckedAt));

    public void InsertBinding(BrokerBinding b) => Exec(
        "INSERT INTO BrokerRunBinding (Id, RunId, AgentId, TicketId, AssignmentEpoch, PolicyVersion, ProviderSessionId, ToolsJson, " +
        "NonceHash, State, CreatedAt, ExpiresAt, ConnectedAt, RevokedAt, RevokeReason) VALUES ($id, $run, $agent, $ticket, $epoch, " +
        "$policy, $session, $tools, $nonce, $state, $at, $exp, $conn, $rev, $reason)", BindingArgs(b));

    public void UpdateBinding(BrokerBinding b) => Exec(
        "UPDATE BrokerRunBinding SET State = $state, ConnectedAt = $conn, RevokedAt = $rev, RevokeReason = $reason WHERE Id = $id",
        BindingArgs(b));

    public BrokerBinding? GetBinding(Guid id) => One("SELECT * FROM BrokerRunBinding WHERE Id = $id", MapBinding, ("$id", id));

    public IReadOnlyList<BrokerBinding> ListBindings(Guid runId) =>
        Query("SELECT * FROM BrokerRunBinding WHERE RunId = $r ORDER BY CreatedAt", MapBinding, ("$r", runId));

    public IReadOnlyList<BrokerBinding> ListOpenBindings() =>
        Query("SELECT * FROM BrokerRunBinding WHERE State <> 'Revoked'", MapBinding);

    private static (string, object?)[] BindingArgs(BrokerBinding b) =>
    [
        ("$id", b.Id), ("$run", b.RunId), ("$agent", b.AgentId), ("$ticket", b.TicketId), ("$epoch", b.AssignmentEpoch),
        ("$policy", b.PolicyVersion), ("$session", b.ProviderSessionId), ("$tools", Db.ToJson(b.Tools)), ("$nonce", b.NonceHash),
        ("$state", b.State), ("$at", b.CreatedAt), ("$exp", b.ExpiresAt), ("$conn", b.ConnectedAt), ("$rev", b.RevokedAt),
        ("$reason", b.RevokeReason),
    ];

    private static BrokerBinding MapBinding(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), RunId = r.G("RunId"), AgentId = r.G("AgentId"), TicketId = r.G("TicketId"),
        AssignmentEpoch = r.L("AssignmentEpoch"), PolicyVersion = r.L("PolicyVersion"), ProviderSessionId = r.SN("ProviderSessionId"),
        Tools = Db.FromJson<List<string>>(r.S("ToolsJson")), NonceHash = r.S("NonceHash"), State = r.S("State"),
        CreatedAt = r.T("CreatedAt"), ExpiresAt = r.T("ExpiresAt"), ConnectedAt = r.TN("ConnectedAt"), RevokedAt = r.TN("RevokedAt"),
        RevokeReason = r.SN("RevokeReason"),
    };

    private static string Key(Guid? profileId) => profileId?.ToString() ?? "default";

    private static ToolModeEvidence Map(SqliteDataReader r) => new()
    {
        ProviderId = r.S("ProviderId"), ProfileId = r.S("ProfileKey") is var k && Guid.TryParse(k, out var g) ? g : null,
        Mode = r.E<ExecutionMode>("Mode"), Transport = r.S("Transport"), Status = r.E<EvidenceStatus>("Status"),
        CliVersion = r.SN("CliVersion"), OsBuild = r.S("OsBuild"), Fingerprint = r.S("Fingerprint"),
        ObservedTools = Db.FromJson<List<string>>(r.S("ObservedToolsJson")), Checks = Db.FromJson<List<ToolCheck>>(r.S("ChecksJson")),
        CheckedAt = r.T("CheckedAt"),
    };
}
