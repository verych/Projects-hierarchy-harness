using Harness.Core.Model;

namespace Harness.IntegrationTests;

/// <summary>Baseline grant shape used by the older tests (Read/Write booleans plus an explicit tool list).</summary>
public sealed record DirectoryGrant(string Path, bool Read, bool Write, bool Execute = false);

/// <summary>
/// Converts the baseline test grants to policy v2 with the same meaning they had: reading needs a read
/// tool, writing needs WriteFile and keeps the old mandatory approval (Ask), deletion stays denied.
/// </summary>
public sealed record LegacyPolicy
{
    public Guid AgentId { get; init; }
    public IReadOnlyList<DirectoryGrant> Directories { get; init; } = [];
    public IReadOnlyList<string> AllowedTools { get; init; } = [];
    public long Version { get; init; }

    public static implicit operator PermissionPolicy(LegacyPolicy p)
    {
        var read = p.AllowedTools.Contains("ReadFile") || p.AllowedTools.Contains("ListFiles");
        var write = p.AllowedTools.Contains("WriteFile");
        return new PermissionPolicy
        {
            AgentId = p.AgentId, Version = p.Version,
            Folders = p.Directories.Select(d => new FolderRule(d.Path, d.Read && read ? Access.Allow : Access.Deny,
                d.Write && write ? Access.Ask : Access.Deny, Access.Deny)).ToList(),
        };
    }
}
