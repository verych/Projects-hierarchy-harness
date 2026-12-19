using Harness.Core.Providers;

namespace Harness.Core.Model;

/// <summary>Connection profile of a provider/account. Secrets are stored only as a reference.</summary>
public sealed class ProviderProfile
{
    public Guid Id { get; init; }
    public string ProviderId { get; init; } = "";
    public string Name { get; set; } = "";
    /// <summary>Adapter specific non-secret settings: URL, executable path, model, timeouts, proxy.</summary>
    public Dictionary<string, string> Settings { get; set; } = [];
    /// <summary>Reference to a DPAPI-protected secret (API key), never the secret itself.</summary>
    public string? SecretRef { get; set; }
    public int MaxConcurrency { get; set; } = 1;
    /// <summary>The user explicitly saved and approved this endpoint.</summary>
    public bool IsConfirmed { get; set; }
    public ProviderCapabilities? Capabilities { get; set; }
}

/// <summary>Application-wide limits. Never silently infinite.</summary>
public sealed record AppLimits
{
    public int GlobalConcurrency { get; init; } = 3;
    public int DefaultMaxRuns { get; init; } = 60;
    public int DefaultMaxTickets { get; init; } = 40;
    public int DefaultMaxRetries { get; init; } = 6;
    public int DefaultDeadlineMinutes { get; init; } = 240;
    public int MaxRetryBackoffSeconds { get; init; } = 600;
}
