using Harness.Core.Model;

namespace Harness.Core.Providers;

/// <summary>
/// The one real I/O boundary towards LLMs (spec 06 provider contract). Adapters normalize their
/// output; the scheduler never trusts exit code alone and validates the structured result itself.
/// </summary>
public interface IAgentProvider
{
    string ProviderId { get; }

    /// <summary>Checks executable/endpoint, version and auth mode. Never starts a paid request silently.</summary>
    Task<ProviderCheckResult> CheckAsync(ProviderProfile profile, CancellationToken ct);

    /// <summary>Last confirmed capabilities or the versioned verified matrix of the adapter.</summary>
    ProviderCapabilities GetCapabilities(ProviderProfile profile);

    Task<ProviderTurnResult> RunTurnAsync(ProviderTurnRequest request, IProgress<ProviderEvent>? progress, CancellationToken ct);
}

public sealed record ProviderCheckResult(
    bool Ok, Availability Availability, string Message, string? ToolVersion, string? AuthMode,
    ProviderCapabilities? Capabilities);

public sealed record ProviderCapabilities
{
    public string AdapterVersion { get; init; } = "";
    public string? ToolVersion { get; init; }
    public DateTime CheckedAt { get; init; }
    public string StructuredOutput { get; init; } = "";
    public bool SupportsCancel { get; init; }
    public bool SupportsResume { get; init; }
    /// <summary>True when the list comes from a verified matrix instead of runtime discovery.</summary>
    public bool FromVerifiedMatrix { get; init; }
    public IReadOnlyList<ModelCapability> Models { get; init; } = [];
    /// <summary>Whether models not in the list may be entered manually (explicitly checked on save).</summary>
    public bool AllowsCustomModel { get; init; }
    public string Notes { get; init; } = "";
    /// <summary>When set, the adapter is not admitted (spec 06 execution boundary) and no run is started.</summary>
    public string? AdmissionBlocker { get; init; }
    /// <summary>
    /// All native tools of the model process are technically off (and checked on every run), so BrokerOnly
    /// and NoTools are possible. False for a CLI whose own shell/patch/subagent tools cannot be removed.
    /// </summary>
    public bool NativeToolsOff { get; init; }
    /// <summary>
    /// The owner explicitly runs this profile without isolation: native tools of the CLI stay on and work with the
    /// rights of the Windows user, harness tools are still given through the broker. Shown everywhere as such.
    /// </summary>
    public bool Unisolated { get; init; }
    /// <summary>Own abilities of the model process shown in capability cards (for example веб-поиск); empty when none.</summary>
    public IReadOnlyList<string> NativeAbilities { get; init; } = [];
    /// <summary>Broker transports of the adapter: json (commands in the answer), mcp (bridge), http (function calls).</summary>
    public IReadOnlyList<string> ToolTransports { get; init; } = [];
    /// <summary>Configuration fingerprint per transport that needs evidence (mcp); a verified proof must match it.</summary>
    public IReadOnlyDictionary<string, string> TransportFingerprints { get; init; } = new Dictionary<string, string>();

    public ModelCapability? FindModel(string modelId) =>
        Models.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Empty lists mean "not supported": such options are not offered and not sent.</summary>
public sealed record ModelCapability
{
    public string Id { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public IReadOnlyList<string> ReasoningEfforts { get; init; } = [];
    public IReadOnlyList<string> ThinkingModes { get; init; } = [];
    public bool SupportsTemperature { get; init; }
    public bool SupportsMaxOutputTokens { get; init; }
    public int? ContextTokens { get; init; }
    /// <summary>Models with the same family keep the provider session when switched.</summary>
    public string Family { get; init; } = "";
}

public sealed record ProviderMessage(string Role, string Content);

public sealed record ProviderTurnRequest
{
    /// <summary>
    /// Scoped Core capability for future MCP/HTTP adapters. No identity may come from tool arguments.
    /// An adapter using it must end/yield its turn on ApprovalRequired; Core replays after the decision.
    /// Existing JSON-only adapters do not need to use it. It is never serialized into model requests.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Tools.ToolSession? Tools { get; init; }
    /// <summary>Admitted transport for the session tools: json, mcp or http. Empty when the run has no tools.</summary>
    public string ToolTransport { get; init; } = "";
    /// <summary>Launch data of the MCP bridge bound to this run (transport mcp only). Contains no secret.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Tools.McpLaunch? Mcp { get; init; }
    public Guid AgentId { get; init; }
    public Guid RunId { get; init; }
    public required ProviderProfile Profile { get; init; }
    public string ModelId { get; init; } = "";
    /// <summary>Already validated against capabilities: unsupported values are null here.</summary>
    public ModelSettings Settings { get; init; } = new();
    public string SystemPrompt { get; init; } = "";
    /// <summary>Full logical context built by the harness, used for a new provider session or stateless APIs.</summary>
    public IReadOnlyList<ProviderMessage> Messages { get; init; } = [];
    /// <summary>Entries not yet seen by the provider session; used together with ResumeSessionId.</summary>
    public IReadOnlyList<ProviderMessage> NewMessages { get; init; } = [];
    /// <summary>Own session of this AgentId only; ownership is checked before the call.</summary>
    public string? ResumeSessionId { get; init; }
    /// <summary>Session id the adapter must create when it supports caller-chosen ids.</summary>
    public string? NewSessionId { get; init; }
    public string ResponseSchemaJson { get; init; } = "";
    /// <summary>Isolated working directory outside the application data folder.</summary>
    public string WorkingDirectory { get; init; } = "";
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>Network route of this run (employee, provider profile, application). Applied per process or HTTP client.</summary>
    public EffectiveNetwork Network { get; init; } = EffectiveNetwork.Direct;
}

public sealed record ProviderUsage(long? InputTokens, long? OutputTokens, decimal? CostUsd);

public sealed record ProviderFailure(FailureKind Kind, string Evidence, DateTime? RetryAfter = null);

public sealed record ProviderTurnResult
{
    public bool Success { get; init; }
    /// <summary>Validated structured output (JSON object text) when Success.</summary>
    public string? OutputJson { get; init; }
    public string? ProviderSessionId { get; init; }
    public ProviderUsage? Usage { get; init; }
    public ProviderFailure? Failure { get; init; }
    /// <summary>Actual auth/payment mode used for the request, e.g. "claude.ai subscription".</summary>
    public string? AuthMode { get; init; }
    /// <summary>False when the adapter could not confirm that its process tree has exited after cancel/timeout.</summary>
    public bool StopConfirmed { get; init; } = true;

    public static ProviderTurnResult Fail(FailureKind kind, string evidence, DateTime? retryAfter = null) =>
        new() { Success = false, Failure = new ProviderFailure(kind, evidence, retryAfter) };
}

/// <summary>NativeAction: the model finished one of its own actions (a command, a file change, a web search).</summary>
public enum ProviderEventKind { Started, TextDelta, Retry, Usage, Diagnostic, Finished, NativeAction }

public sealed record ProviderEvent(ProviderEventKind Kind, string Text);

/// <summary>
/// Optional adapter part behind "Проверить ограничения": starts the installed CLI with exactly the run
/// configuration, observes the tools it really offers and stops it before the model is asked anything.
/// The result is evidence for this CLI version and configuration only.
/// </summary>
public interface IToolModeVerifier
{
    Task<Model.ToolModeEvidence> VerifyAsync(ProviderProfile profile, Model.ExecutionMode mode, string transport,
        Tools.McpLaunch? probe, CancellationToken ct);
}
