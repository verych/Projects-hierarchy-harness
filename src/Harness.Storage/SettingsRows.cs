using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Microsoft.Data.Sqlite;

namespace Harness.Storage;

internal sealed class SettingsRows(SqliteConnection c, SqliteTransaction tx) : Rows(c, tx), ISettingsData
{
    public string? Get(string key) => Scalar("SELECT Value FROM AppSetting WHERE Key = $k", ("$k", key)) as string;

    public void Set(string key, string value) => Exec(
        "INSERT INTO AppSetting (Key, Value) VALUES ($k, $v) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value",
        ("$k", key), ("$v", value));

    public IReadOnlyList<ProviderProfile> ListProfiles() => Query("SELECT * FROM ProviderProfile ORDER BY Name", MapProfile);

    public ProviderProfile? GetProfile(Guid id) => One("SELECT * FROM ProviderProfile WHERE Id = $id", MapProfile, ("$id", id));

    public void UpsertProfile(ProviderProfile p) => Exec(
        "INSERT INTO ProviderProfile (Id, ProviderId, Name, SettingsJson, SecretRef, MaxConcurrency, IsConfirmed, CapabilitiesJson) " +
        "VALUES ($id, $p, $n, $s, $sec, $mc, $conf, $cap) ON CONFLICT(Id) DO UPDATE SET Name = excluded.Name, " +
        "SettingsJson = excluded.SettingsJson, SecretRef = excluded.SecretRef, MaxConcurrency = excluded.MaxConcurrency, " +
        "IsConfirmed = excluded.IsConfirmed, CapabilitiesJson = excluded.CapabilitiesJson",
        ("$id", p.Id), ("$p", p.ProviderId), ("$n", p.Name), ("$s", Db.ToJson(p.Settings)), ("$sec", p.SecretRef),
        ("$mc", p.MaxConcurrency), ("$conf", p.IsConfirmed),
        ("$cap", p.Capabilities is null ? null : Db.ToJson(p.Capabilities)));

    /// <summary>Rules live in RulesJson (migration 007); the frozen legacy columns are history only.</summary>
    public PermissionPolicy GetPolicy(Guid agentId) => One("SELECT AgentId, RulesJson, Version FROM PermissionPolicy WHERE AgentId = $a",
        r => (r.SN("RulesJson") is { } rules ? Db.FromJson<PermissionPolicy>(rules) : new PermissionPolicy())
            with { AgentId = r.G("AgentId"), Version = r.L("Version") }, ("$a", agentId)) ?? new PermissionPolicy { AgentId = agentId };

    public void UpsertPolicy(PermissionPolicy p) => Exec(
        "INSERT INTO PermissionPolicy (AgentId, DirectoriesJson, AllowedToolsJson, RulesJson, Version) VALUES ($a, '[]', '[]', $r, $v) " +
        "ON CONFLICT(AgentId) DO UPDATE SET RulesJson = excluded.RulesJson, DirectoriesJson = '[]', AllowedToolsJson = '[]', " +
        "Version = excluded.Version",
        ("$a", p.AgentId), ("$r", Db.ToJson(p with { AgentId = Guid.Empty, Version = 0 })), ("$v", p.Version));

    public void UpsertAvailability(AvailabilitySnapshot s) => Exec(
        "INSERT INTO AgentAvailabilitySnapshot (ProviderKey, Availability, Reason, CheckedAt) VALUES ($k, $a, $r, $at) " +
        "ON CONFLICT(ProviderKey) DO UPDATE SET Availability = excluded.Availability, Reason = excluded.Reason, CheckedAt = excluded.CheckedAt",
        ("$k", s.ProviderKey), ("$a", s.Availability), ("$r", s.Reason), ("$at", s.CheckedAt));

    public IReadOnlyList<AvailabilitySnapshot> ListAvailability() => Query("SELECT * FROM AgentAvailabilitySnapshot",
        r => new AvailabilitySnapshot(r.S("ProviderKey"), r.E<Availability>("Availability"), r.S("Reason"), r.T("CheckedAt")));

    private static ProviderProfile MapProfile(SqliteDataReader r)
    {
        var cap = r.SN("CapabilitiesJson");
        return new ProviderProfile
        {
            Id = r.G("Id"), ProviderId = r.S("ProviderId"), Name = r.S("Name"),
            Settings = Db.FromJson<Dictionary<string, string>>(r.S("SettingsJson")), SecretRef = r.SN("SecretRef"),
            MaxConcurrency = r.I("MaxConcurrency"), IsConfirmed = r.B("IsConfirmed"),
            Capabilities = cap is null ? null : Db.FromJson<ProviderCapabilities>(cap),
        };
    }
}
