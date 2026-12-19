using Harness.Core.Providers;

namespace Harness.Providers.Claude;

/// <summary>
/// Versioned verified matrix: the CLI cannot list models or parameters, so only values checked in
/// spike 00 (2.1.306, 2026-10-23) are offered. Thinking, temperature and max output are not exposed by
/// the CLI flags and therefore not offered at all.
/// </summary>
public static class ClaudeMatrix
{
    public const string VerifiedFamily = "2.1.x";

    private static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];

    public static bool IsVerifiedVersion(string version) => version.StartsWith("2.1.", StringComparison.Ordinal);

    /// <summary>Changes whenever the MCP launch contract changes; old evidence then stops matching.</summary>
    public const string McpContract = "claude-mcp-1:--tools \"\" --mcp-config --strict-mcp-config --allowedTools --setting-sources \"\"";

    /// <summary>Boundary facts of this adapter; applied over stored capabilities so an old check cannot widen them.</summary>
    public static ProviderCapabilities WithBoundary(ProviderCapabilities caps) => caps with
    {
        NativeToolsOff = true,
        ToolTransports = ["json", "mcp"],
        TransportFingerprints = new Dictionary<string, string> { ["mcp"] = $"{McpContract}|cli={caps.ToolVersion ?? "?"}" },
    };

    public static ProviderCapabilities Capabilities(string? version, DateTime checkedAt) => WithBoundary(new()
    {
        AdapterVersion = "claude-adapter-1",
        ToolVersion = version,
        CheckedAt = checkedAt,
        StructuredOutput = "--json-schema (StructuredOutput)",
        SupportsCancel = true,
        SupportsResume = true,
        FromVerifiedMatrix = true,
        AllowsCustomModel = true,
        Models =
        [
            Model("haiku", "Claude Haiku (алиас)", "haiku"),
            Model("sonnet", "Claude Sonnet (алиас)", "sonnet"),
            Model("opus", "Claude Opus (алиас)", "opus"),
            Model("fable", "Claude Fable (алиас)", "fable"),
        ],
        Notes = "Встроенные инструменты CLI, чужие MCP, настройки и slash-команды отключены. Инструменты харнеса - командами в ответе " +
                "или через проверенный мост MCP. Spike 00: haiku проверен реальным запросом; остальные алиасы приняты по справке CLI.",
    });

    private static ModelCapability Model(string id, string name, string family) => new()
    {
        Id = id, DisplayName = name, ReasoningEfforts = Efforts, ThinkingModes = [], SupportsTemperature = false,
        SupportsMaxOutputTokens = false, ContextTokens = 200_000, Family = family,
    };
}
