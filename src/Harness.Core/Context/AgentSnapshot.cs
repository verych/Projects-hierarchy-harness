using System.Text.Json;
using Harness.Core.Model;

namespace Harness.Core.Context;

/// <summary>
/// Immutable settings of one run (ConfigVersion snapshot). Edits in the designer apply to the next run.
/// </summary>
public sealed record AgentSnapshot
{
    public long ConfigVersion { get; init; }
    public string Name { get; init; } = "";
    public string Role { get; init; } = "";
    public string RoleDescription { get; init; } = "";
    public string Instructions { get; init; } = "";
    public string ProviderId { get; init; } = "";
    public Guid? ProfileId { get; init; }
    public string ModelId { get; init; } = "";
    public ModelSettings Model { get; init; } = new();
    public RunSettings Run { get; init; } = new();
    public ContextSettings Context { get; init; } = new();
    /// <summary>The employee's own network setting at run creation; a later change applies to the next run.</summary>
    public NetworkSettings Network { get; init; } = new();

    public static AgentSnapshot From(Agent a) => new()
    {
        ConfigVersion = a.ConfigVersion, Name = a.Name, Role = a.Role, RoleDescription = a.RoleDescription,
        Instructions = a.Instructions, ProviderId = a.ProviderId, ProfileId = a.ProfileId, ModelId = a.ModelId,
        Model = a.Model, Run = a.Run, Context = a.Context,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static AgentSnapshot Parse(string json) => JsonSerializer.Deserialize<AgentSnapshot>(json, Options) ?? new AgentSnapshot();

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}
