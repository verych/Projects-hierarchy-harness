using System.Text.Json;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Tools;

/// <summary>A working folder of the whole team with its purpose ("спецификации", "код", "примеры") and the team's access.</summary>
public sealed record TeamFolder(string Path, string Purpose, Access Read, Access Write, Access Delete)
{
    public FolderRule Rule => new(Path, Read, Write, Delete);
}

/// <summary>
/// Team folders are stored once per team and written into every employee's own permissions (the rights engine
/// stays per agent and is the only one that decides). Employees added later get them on creation. The purposes
/// reach agents through capability cards and ticket conditions, so they know where specs are and where code goes.
/// </summary>
public static class TeamFolders
{
    private static string Key(Guid teamId) => "team.folders." + teamId.ToString("N");

    public static IReadOnlyList<TeamFolder> List(IDataSession s, Guid teamId) =>
        s.Settings.Get(Key(teamId)) is { Length: > 0 } json ? JsonSerializer.Deserialize<List<TeamFolder>>(json) ?? [] : [];

    /// <summary>The purpose of a granted folder, when it is one of the team's folders.</summary>
    public static string? PurposeOf(IDataSession s, Guid teamId, string path) =>
        List(s, teamId).FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase))?.Purpose is { Length: > 0 } purpose ? purpose : null;

    /// <summary>Replaces the team list and rewrites the team rules in every employee's policy; returns how many employees changed.</summary>
    public static int Replace(IDataSession s, Guid teamId, IReadOnlyList<TeamFolder> folders)
    {
        var previous = List(s, teamId);
        s.Settings.Set(Key(teamId), JsonSerializer.Serialize(folders));
        var managed = previous.Concat(folders).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = 0;
        foreach (var agent in s.Teams.ListAgents(teamId, false))
        {
            var policy = s.Settings.GetPolicy(agent.Id);
            var own = policy.Folders.Where(f => !managed.Contains(f.Path)).ToList();
            s.Settings.UpsertPolicy(policy with { AgentId = agent.Id, Folders = [.. own, .. folders.Select(f => f.Rule)], Version = policy.Version + 1 });
            changed++;
        }
        return changed;
    }

    /// <summary>A new employee gets the team folders right away.</summary>
    public static void GrantTo(IDataSession s, Agent agent)
    {
        var folders = List(s, agent.TeamId);
        if (folders.Count == 0)
            return;
        var policy = s.Settings.GetPolicy(agent.Id);
        var paths = folders.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        s.Settings.UpsertPolicy(policy with
        {
            AgentId = agent.Id, Folders = [.. policy.Folders.Where(f => !paths.Contains(f.Path)), .. folders.Select(f => f.Rule)], Version = policy.Version + 1,
        });
    }
}
