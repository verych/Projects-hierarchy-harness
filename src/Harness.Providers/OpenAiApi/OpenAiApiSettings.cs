using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Providers.OpenAiApi;

/// <summary>
/// Non-secret profile settings: baseUrl (.../v1), model, structured mode, context size and timeouts.
/// connectTimeoutSeconds caps the wait for the first response (check and turn start); turnTimeoutSeconds
/// caps a whole model call from the profile side. Both are explicit user choices, never magic.
/// </summary>
public sealed record OpenAiApiSettings(string BaseUrl, string Model, string StructuredMode, int ContextTokens,
    int ConnectTimeoutSeconds, int TurnTimeoutSeconds, string AuthMode, string? Problem)
{
    public bool IsLocal => Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host.StartsWith("192.168.", StringComparison.Ordinal)
        || u.Host.StartsWith("10.", StringComparison.Ordinal) || u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase));

    public Uri Url(string path) => new(BaseUrl.TrimEnd('/') + "/" + path);

    /// <summary>
    /// The first token of a big context can take minutes of prefill: that silence is work, not a hang. An unreachable
    /// server fails at once on connect, so a short default only cut healthy turns.
    /// </summary>
    public const int DefaultFirstResponseSeconds = 180;

    public static OpenAiApiSettings From(ProviderProfile p)
    {
        var url = p.Settings.GetValueOrDefault("baseUrl") ?? "";
        var model = p.Settings.GetValueOrDefault("model") ?? "";
        var mode = p.Settings.GetValueOrDefault("structuredMode") ?? "json_schema";
        var ctx = int.TryParse(p.Settings.GetValueOrDefault("contextTokens"), out var n) && n > 0 ? n : 32_000;
        var connect = int.TryParse(p.Settings.GetValueOrDefault("connectTimeoutSeconds"), out var c) ? c : DefaultFirstResponseSeconds;
        var turn = int.TryParse(p.Settings.GetValueOrDefault("turnTimeoutSeconds"), out var t) ? t : 120;
        string? problem = null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            problem = "Укажите адрес OpenAI-совместимого сервера вида http://127.0.0.1:11434/v1.";
        else if (mode is not ("json_schema" or "json_object"))
            problem = "Режим structured output должен быть json_schema или json_object.";
        else if (connect is < 1 or > 600 || turn is < 1 or > 3600)
            problem = "Таймауты задаются в секундах: подключение 1-600, ответ модели 1-3600.";
        return new OpenAiApiSettings(url, model, mode, ctx, connect, turn, p.SecretRef is null ? "без ключа" : "api-key", problem);
    }
}

/// <summary>
/// Capabilities of the selected OpenAI-compatible profile. Models come from /v1/models when the server
/// provides it, otherwise only the configured model is offered. Reasoning effort and thinking are not
/// part of this profile and are never sent.
/// </summary>
public static class OpenAiApiCapabilities
{
    /// <summary>The HTTP model has no native tools at all: every action is a harness tool executed by Core.</summary>
    public static ProviderCapabilities WithBoundary(this ProviderCapabilities caps) => caps with
    {
        NativeToolsOff = true,
        ToolTransports = ["json", "http"],
    };

    /// <summary>
    /// The model's context comes from the server when /models reports it (max_input_tokens, context_length,
    /// max_model_len); a contextTokens value in the profile is used only when the user set it explicitly or the server is silent.
    /// </summary>
    public static ProviderCapabilities Build(OpenAiApiSettings s, IReadOnlyList<string> discovered, DateTime checkedAt, string? server,
        IReadOnlyDictionary<string, int>? serverContext = null, bool contextExplicit = false)
    {
        var ids = discovered.Count > 0 ? discovered : string.IsNullOrWhiteSpace(s.Model) ? [] : [s.Model];
        return new ProviderCapabilities
        {
            AdapterVersion = OpenAiApiProvider.AdapterVersion,
            ToolVersion = server,
            CheckedAt = checkedAt,
            StructuredOutput = "response_format " + s.StructuredMode,
            SupportsCancel = true,
            SupportsResume = false,
            FromVerifiedMatrix = discovered.Count == 0,
            AllowsCustomModel = false,
            Models = ids.Select(id => new ModelCapability
            {
                Id = id, DisplayName = id, SupportsTemperature = true, SupportsMaxOutputTokens = true,
                ContextTokens = !contextExplicit && serverContext?.GetValueOrDefault(id) is > 0 and var reported ? reported : s.ContextTokens, Family = id,
            }).ToList(),
            Notes = "OpenAI-совместимый профиль. Отмена прекращает ожидание HTTP, но не гарантирует остановку генерации на сервере.",
        }.WithBoundary();
    }
}
