using Harness.Core.Data;
using Harness.Core.Model;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class TeamRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), ITeamData
{
    private const string AgentColumns =
        "Id, TeamId, ParentId, Name, Role, RoleDescription, Instructions, ProviderId, ProfileId, ModelId, " +
        "ModelSettingsJson, RunSettingsJson, ContextSettingsJson, IsEnabled, IsArchived, ConfigVersion, CanvasX, CanvasY, CreatedAt";

    public Team? GetTeam(Guid id) => One("SELECT * FROM Team WHERE Id = $id", MapTeam, ("$id", id));

    public IReadOnlyList<Team> ListTeams(bool includeArchived) =>
        Query($"SELECT * FROM Team {(includeArchived ? "" : "WHERE IsArchived = 0")} ORDER BY CreatedAt", MapTeam);

    public void InsertTeam(Team t) => Exec(
        "INSERT INTO Team (Id, Name, RootAgentId, Version, IsArchived, CreatedAt) VALUES ($id, $name, $root, $v, $arch, $at)",
        ("$id", t.Id), ("$name", t.Name), ("$root", t.RootAgentId), ("$v", t.Version), ("$arch", t.IsArchived), ("$at", t.CreatedAt));

    public void UpdateTeam(Team t) => Exec(
        "UPDATE Team SET Name = $name, RootAgentId = $root, Version = $v, IsArchived = $arch WHERE Id = $id",
        ("$id", t.Id), ("$name", t.Name), ("$root", t.RootAgentId), ("$v", t.Version), ("$arch", t.IsArchived));

    public Agent? GetAgent(Guid id) => One($"SELECT {AgentColumns} FROM Agent WHERE Id = $id", MapAgent, ("$id", id));

    public IReadOnlyList<Agent> ListAgents(Guid teamId, bool includeArchived) => Query(
        $"SELECT {AgentColumns} FROM Agent WHERE TeamId = $t {(includeArchived ? "" : "AND IsArchived = 0")} ORDER BY CreatedAt, Id",
        MapAgent, ("$t", teamId));

    public void InsertAgent(Agent a) => Exec(
        $"INSERT INTO Agent ({AgentColumns}) VALUES ($id, $team, $parent, $name, $role, $desc, $instr, $prov, $prof, $model, " +
        "$ms, $rs, $cs, $en, $arch, $cv, $x, $y, $at)", AgentArgs(a));

    public void UpdateAgent(Agent a) => Exec(
        "UPDATE Agent SET ParentId = $parent, Name = $name, Role = $role, RoleDescription = $desc, Instructions = $instr, " +
        "ProviderId = $prov, ProfileId = $prof, ModelId = $model, ModelSettingsJson = $ms, RunSettingsJson = $rs, " +
        "ContextSettingsJson = $cs, IsEnabled = $en, IsArchived = $arch, ConfigVersion = $cv, CanvasX = $x, CanvasY = $y " +
        "WHERE Id = $id", AgentArgs(a));

    private static (string, object?)[] AgentArgs(Agent a) =>
    [
        ("$id", a.Id), ("$team", a.TeamId), ("$parent", a.ParentId), ("$name", a.Name), ("$role", a.Role),
        ("$desc", a.RoleDescription), ("$instr", a.Instructions), ("$prov", a.ProviderId), ("$prof", a.ProfileId),
        ("$model", a.ModelId), ("$ms", Db.ToJson(a.Model)), ("$rs", Db.ToJson(a.Run)), ("$cs", Db.ToJson(a.Context)),
        ("$en", a.IsEnabled), ("$arch", a.IsArchived), ("$cv", a.ConfigVersion), ("$x", a.CanvasX), ("$y", a.CanvasY),
        ("$at", a.CreatedAt),
    ];

    private static Team MapTeam(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), Name = r.S("Name"), RootAgentId = r.G("RootAgentId"), Version = r.L("Version"),
        IsArchived = r.B("IsArchived"), CreatedAt = r.T("CreatedAt"),
    };

    private static Agent MapAgent(SqliteDataReader r) => new()
    {
        Id = r.G("Id"), TeamId = r.G("TeamId"), ParentId = r.GN("ParentId"), Name = r.S("Name"), Role = r.S("Role"),
        RoleDescription = r.S("RoleDescription"), Instructions = r.S("Instructions"), ProviderId = r.S("ProviderId"),
        ProfileId = r.GN("ProfileId"), ModelId = r.S("ModelId"),
        Model = Db.FromJson<ModelSettings>(r.S("ModelSettingsJson")),
        Run = Db.FromJson<RunSettings>(r.S("RunSettingsJson")),
        Context = Db.FromJson<ContextSettings>(r.S("ContextSettingsJson")),
        IsEnabled = r.B("IsEnabled"), IsArchived = r.B("IsArchived"), ConfigVersion = r.L("ConfigVersion"),
        CanvasX = r.D("CanvasX"), CanvasY = r.D("CanvasY"), CreatedAt = r.T("CreatedAt"),
    };
}
