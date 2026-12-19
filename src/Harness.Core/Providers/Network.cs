using System.Text.Json;
using System.Text.Json.Serialization;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Providers;

/// <summary>
/// Resolved route of one run: System, Direct or CustomHttpProxy plus where it came from. The proxy URL may
/// carry credentials resolved from the secret store right before the launch; it is never serialized.
/// </summary>
public sealed record EffectiveNetwork(NetworkMode Mode, string Source)
{
    [JsonIgnore]
    public string? ProxyUrl { get; init; }
    public string? NoProxy { get; init; }
    /// <summary>Proxy address without credentials, safe for logs and the UI.</summary>
    public string? SafeProxy { get; init; }

    public static readonly EffectiveNetwork Direct = new(NetworkMode.Direct, "приложение");
}

/// <summary>
/// Network profiles (spec 11 section E): per employee, then provider profile, then application default
/// (EffectiveNetwork = AgentOverride ?? ProviderDefault ?? AppDefault). Settings live in AppSetting rows,
/// so no table changes; a run captures the resolved route in its snapshot and keeps it until it ends.
/// </summary>
public static class NetworkProfiles
{
    public const string AppKey = "app.network";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    public static NetworkSettings ForAgent(IDataSession s, Guid agentId) =>
        s.Settings.Get(Key(agentId)) is { } json ? JsonSerializer.Deserialize<NetworkSettings>(json, Json) ?? new() : new();

    public static void SetForAgent(IDataSession s, Guid agentId, NetworkSettings settings) =>
        s.Settings.Set(Key(agentId), JsonSerializer.Serialize(Validate(settings), Json));

    public static NetworkSettings ForApp(IDataSession s) =>
        s.Settings.Get(AppKey) is { } json ? JsonSerializer.Deserialize<NetworkSettings>(json, Json) ?? new() { Mode = NetworkMode.Direct }
            : new() { Mode = NetworkMode.Direct };

    public static void SetForApp(IDataSession s, NetworkSettings settings)
    {
        if (settings.Mode == NetworkMode.Inherit)
            throw HarnessException.Invalid("У приложения нет уровня выше: выберите System, Direct или свой прокси.");
        s.Settings.Set(AppKey, JsonSerializer.Serialize(Validate(settings), Json));
    }

    /// <summary>Provider profile level: networkMode (System/Direct/CustomHttpProxy) and the legacy "proxy" setting.</summary>
    public static NetworkSettings? ForProfile(ProviderProfile profile)
    {
        var proxy = profile.Settings.GetValueOrDefault("proxy");
        if (Enum.TryParse<NetworkMode>(profile.Settings.GetValueOrDefault("networkMode"), out var mode) && mode != NetworkMode.Inherit)
            return new NetworkSettings { Mode = mode, ProxyUrl = proxy, NoProxy = profile.Settings.GetValueOrDefault("noProxy") };
        return string.IsNullOrWhiteSpace(proxy) ? null
            : new NetworkSettings { Mode = NetworkMode.CustomHttpProxy, ProxyUrl = proxy, NoProxy = profile.Settings.GetValueOrDefault("noProxy") };
    }

    public static EffectiveNetwork Resolve(NetworkSettings agent, ProviderProfile? profile, NetworkSettings app, Func<string, string?>? secrets)
    {
        var (chosen, source) = agent.Mode != NetworkMode.Inherit ? (agent, "сотрудник")
            : profile is not null && ForProfile(profile) is { } fromProfile ? (fromProfile, "профиль подключения")
            : (app.Mode == NetworkMode.Inherit ? new NetworkSettings { Mode = NetworkMode.Direct } : app, "приложение");
        if (chosen.Mode != NetworkMode.CustomHttpProxy)
            return new EffectiveNetwork(chosen.Mode, source);
        var url = new Uri(chosen.ProxyUrl!);
        var withCredentials = chosen.CredentialRef is { } reference && secrets?.Invoke(reference) is { Length: > 0 } secret
            ? new UriBuilder(url) { UserName = Uri.EscapeDataString(secret.Split(':', 2)[0]), Password = Uri.EscapeDataString(secret.Split(':', 2).ElementAtOrDefault(1) ?? "") }.Uri.ToString()
            : url.ToString();
        return new EffectiveNetwork(NetworkMode.CustomHttpProxy, source)
        {
            ProxyUrl = withCredentials.TrimEnd('/'), SafeProxy = $"{url.Scheme}://{url.Host}:{url.Port}",
            NoProxy = string.IsNullOrWhiteSpace(chosen.NoProxy) ? "localhost,127.0.0.1,::1" : chosen.NoProxy,
        };
    }

    /// <summary>Only http/https proxies without inline credentials; SOCKS is refused with the hint from spec 11 E1.</summary>
    public static NetworkSettings Validate(NetworkSettings settings)
    {
        if (!Enum.IsDefined(settings.Mode))
            throw HarnessException.Invalid("Неизвестный сетевой режим.");
        if (settings.Mode != NetworkMode.CustomHttpProxy)
            return settings with { ProxyUrl = null, CredentialRef = null };
        if (!Uri.TryCreate(settings.ProxyUrl, UriKind.Absolute, out var uri))
            throw HarnessException.Invalid("Укажите адрес прокси вида http://127.0.0.1:10809.");
        if (uri.Scheme.StartsWith("socks", StringComparison.OrdinalIgnoreCase))
            throw HarnessException.Invalid("SOCKS-прокси Claude Code не поддерживает: укажите HTTP-порт того же клиента (например v2rayN: 10809 вместо 10808).");
        if (uri.Scheme is not ("http" or "https"))
            throw HarnessException.Invalid("Прокси должен быть http:// или https://.");
        if (uri.UserInfo.Length > 0)
            throw HarnessException.Invalid("Логин и пароль прокси не пишутся в адрес: сохраните их как секрет.");
        return settings with { ProxyUrl = $"{uri.Scheme}://{uri.Host}:{uri.Port}" };
    }

    private static string Key(Guid agentId) => "agent.network." + agentId.ToString("N");
}
