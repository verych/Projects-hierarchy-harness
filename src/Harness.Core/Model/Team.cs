namespace Harness.Core.Model;

public sealed class Team
{
    public Guid Id { get; init; }
    public string Name { get; set; } = "";
    public Guid RootAgentId { get; set; }
    /// <summary>Tree version, incremented by every structural change of the team.</summary>
    public long Version { get; set; }
    public bool IsArchived { get; set; }
    public DateTime CreatedAt { get; init; }
}
