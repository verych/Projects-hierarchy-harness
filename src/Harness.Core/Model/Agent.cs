namespace Harness.Core.Model;

/// <summary>Employee of a team. All settings are strictly per AgentId (spec 02).</summary>
public sealed class Agent
{
    public Guid Id { get; init; }
    public Guid TeamId { get; init; }
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    /// <summary>Short specialization shown to the direct manager.</summary>
    public string RoleDescription { get; set; } = "";
    /// <summary>Private instructions, never shown to other agents.</summary>
    public string Instructions { get; set; } = "";
    public string ProviderId { get; set; } = ProviderIds.Test;
    public Guid? ProfileId { get; set; }
    public string ModelId { get; set; } = "";
    public ModelSettings Model { get; set; } = new();
    public RunSettings Run { get; set; } = new();
    public ContextSettings Context { get; set; } = new();
    public bool IsEnabled { get; set; } = true;
    public bool IsArchived { get; set; }
    /// <summary>Incremented on every settings change; a run uses an immutable snapshot of one version.</summary>
    public long ConfigVersion { get; set; } = 1;
    public double CanvasX { get; set; }
    public double CanvasY { get; set; }
    public DateTime CreatedAt { get; init; }
}

/// <summary>Null means Default: no override is sent to the provider.</summary>
public sealed record ModelSettings
{
    public string? ReasoningEffort { get; init; }
    public string? Thinking { get; init; }
    public int? MaxOutputTokens { get; init; }
    public double? Temperature { get; init; }
}

public sealed record RunSettings
{
    public int MaxTurns { get; init; } = 12;
    /// <summary>Allowed silence of the provider (no tokens, tool calls or commands) before a turn counts as hung; not a work limit.</summary>
    public int StepTimeoutSeconds { get; init; } = 900;
    public int MaxRetries { get; init; } = 2;
}

public sealed record ContextSettings
{
    /// <summary>Context window in tokens; null means "take from the provider capabilities".</summary>
    public int? ContextLimitTokens { get; init; }
    public int ReserveForResponseTokens { get; init; } = 4000;
    public bool CompressionEnabled { get; init; } = true;
    /// <summary>How many latest history entries are always kept verbatim after compression.</summary>
    public int KeepRecentEntries { get; init; } = 12;
}

public static class ProviderIds
{
    public const string Codex = "codex";
    public const string Claude = "claude";
    /// <summary>Any OpenAI-compatible HTTP server (LiteLLM, vLLM, Ollama, llama.cpp, LM Studio).</summary>
    public const string Api = "api";
    /// <summary>Deterministic scripted provider. Shown in UI with an explicit "test" label.</summary>
    public const string Test = "test";

    public static readonly IReadOnlyList<string> All = [Codex, Claude, Api, Test];
}

/// <summary>Network route of one employee (spec 11 section E2). Inherit takes the provider profile, then the application.</summary>
public enum NetworkMode { Inherit, System, Direct, CustomHttpProxy }

/// <summary>
/// Persisted network settings. The proxy password is never stored here: CredentialRef points to a
/// DPAPI-protected secret. Direct only removes our proxy settings; it does not bypass a system VPN or TUN.
/// </summary>
public sealed record NetworkSettings
{
    public NetworkMode Mode { get; init; } = NetworkMode.Inherit;
    public string? ProxyUrl { get; init; }
    public string? NoProxy { get; init; }
    public string? CredentialRef { get; init; }
}
