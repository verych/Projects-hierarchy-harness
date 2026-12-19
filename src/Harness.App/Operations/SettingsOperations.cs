using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Providers.Claude;
using Harness.Storage;

namespace Harness.App.Operations;

/// <summary>Provider profiles, connection checks, limits and persisted UI state. Secrets never travel to the UI.</summary>
public sealed class SettingsOperations(HarnessRuntime rt, SecretStore secrets)
{
    private const int MaxUiStateChars = 200_000;

    public void Register(BridgeDispatcher d)
    {
        d.Register("providers.list", p =>
        {
            p.NoOtherFields();
            return rt.Store.Read(s => new
            {
                providers = rt.Providers.ProviderIds,
                profiles = s.Settings.ListProfiles().Select(ToDto).Append(ToDto(Core.Providers.ProviderRegistry.TestProfile)).ToList(),
                availability = s.Settings.ListAvailability(),
            });
        });
        d.Register("providers.save", p =>
        {
            var id = p.OptId("id") ?? Guid.NewGuid();
            var providerId = p.Enum("providerId", ProviderIds.Claude, ProviderIds.Codex, ProviderIds.Api);
            var name = p.Str("name", 200);
            var settings = p.Obj<Dictionary<string, string>>("settings", BridgeDispatcher.Json);
            var maxConcurrency = p.OptInt("maxConcurrency", 1, 1, 32);
            var secret = p.OptStr("secret", 4000);
            var clearSecret = p.OptBool("clearSecret", false);
            p.NoOtherFields();
            return Save(id, providerId, name, settings, maxConcurrency, secret, clearSecret);
        });
        d.Register("providers.check", async (p, ct) =>
        {
            var id = p.Id("profileId");
            p.NoOtherFields();
            return await Check(id, ct);
        });
        d.Register("providers.detectClaude", p =>
        {
            p.NoOtherFields();
            return ClaudeLocator.Candidates().Where(File.Exists).Distinct().ToList();
        });
        d.Register("settings.limits", p =>
        {
            p.NoOtherFields();
            return rt.Limits;
        });
        d.Register("settings.saveLimits", p =>
        {
            var limits = p.Obj<AppLimits>("limits", BridgeDispatcher.Strict);
            p.NoOtherFields();
            rt.SaveLimits(limits);
            return rt.Limits;
        });
        d.Register("ui.get", p =>
        {
            var key = UiKey(p.Str("key", 100));
            p.NoOtherFields();
            return rt.Store.Read(s => s.Settings.Get(key));
        });
        d.Register("ui.set", p =>
        {
            var key = UiKey(p.Str("key", 100));
            var value = p.Str("value", MaxUiStateChars);
            p.NoOtherFields();
            rt.Store.Write(s => { s.Settings.Set(key, value); return 0; });
            return true;
        });
    }

    private object Save(Guid id, string providerId, string name, Dictionary<string, string> settings, int maxConcurrency, string? secret, bool clearSecret)
    {
        var allowed = new HashSet<string> { "executable", "proxy", "baseUrl", "model", "structuredMode", "contextTokens", "connectTimeoutSeconds",
            "turnTimeoutSeconds", "toolTransport", "networkMode", "noProxy", "isolation", "codexSandbox", "webSearch" };
        if (settings.Keys.FirstOrDefault(k => !allowed.Contains(k)) is { } bad)
            throw HarnessException.Invalid($"Неизвестная настройка профиля: {bad}.");
        if (settings.GetValueOrDefault("webSearch") is { } webSearch && webSearch != "off")
            throw HarnessException.Invalid("Настройка webSearch принимает только off (веб-поиск выключен).");
        if (settings.GetValueOrDefault("isolation") is { } isolation && isolation != "off")
            throw HarnessException.Invalid("Настройка isolation принимает только off (Codex без изоляции).");
        if (settings.GetValueOrDefault("codexSandbox") is { } sandbox && sandbox is not ("read-only" or "workspace-write" or "danger-full-access"))
            throw HarnessException.Invalid("Песочница Codex: read-only, workspace-write или danger-full-access.");
        if (settings.GetValueOrDefault("model") is { } model && model.StartsWith("sk-", StringComparison.Ordinal))
            throw HarnessException.Invalid("В поле «Модель» похоже вставлен API-ключ. Ключ укажите в поле «API-ключ», а в модели её имя, например code-fast.");
        if (settings.GetValueOrDefault("toolTransport") is { } transport && transport is not ("json" or "mcp" or "http"))
            throw HarnessException.Invalid("Транспорт инструментов: json, mcp или http.");
        if (settings.GetValueOrDefault("networkMode") is { } mode && !Enum.TryParse<Core.Model.NetworkMode>(mode, out _))
            throw HarnessException.Invalid("Сетевой режим профиля: Inherit, System, Direct или CustomHttpProxy.");
        if (settings.GetValueOrDefault("proxy") is { Length: > 0 } proxy)
            Core.Providers.NetworkProfiles.Validate(new Core.Model.NetworkSettings { Mode = Core.Model.NetworkMode.CustomHttpProxy, ProxyUrl = proxy });
        return rt.Store.Write(s =>
        {
            var existing = s.Settings.GetProfile(id);
            if (existing is not null && existing.ProviderId != providerId)
                throw HarnessException.Invalid("Провайдер профиля не меняется: создайте новый профиль.");
            var reference = existing?.SecretRef;
            if (clearSecret && reference is not null)
            {
                secrets.Delete(reference);
                reference = null;
            }
            if (!string.IsNullOrEmpty(secret))
            {
                reference = secrets.Save(secret, reference);
                rt.Masker.Register(secret);
            }
            var profile = new ProviderProfile
            {
                Id = id, ProviderId = providerId, Name = name, Settings = settings, SecretRef = reference, MaxConcurrency = maxConcurrency,
                // Saving is the explicit user approval of this endpoint; capabilities are re-checked separately.
                IsConfirmed = true, Capabilities = SameEndpoint(existing, settings) ? existing?.Capabilities : null,
            };
            s.Settings.UpsertProfile(profile);
            rt.Log.Emit(s, new EventScope(), EventTypes.TeamChanged, $"Сохранён профиль подключения {name} ({providerId})", byUser: true);
            return ToDto(profile);
        });
    }

    private async Task<object> Check(Guid id, CancellationToken ct)
    {
        var profile = rt.Store.Read(s => s.Settings.GetProfile(id)) ?? throw HarnessException.NotFound("Профиль");
        var provider = rt.Providers.Get(profile.ProviderId) ?? throw HarnessException.NotFound("Адаптер");
        var result = await provider.CheckAsync(profile, ct);
        rt.Store.Write(s =>
        {
            if (result.Capabilities is not null)
            {
                profile.Capabilities = result.Capabilities;
                s.Settings.UpsertProfile(profile);
            }
            s.Settings.UpsertAvailability(new AvailabilitySnapshot(Core.Providers.ProviderRegistry.AccountKey(profile.ProviderId, profile.Id),
                result.Availability, result.Message, s.Now));
            return rt.Log.Emit(s, new EventScope(), EventTypes.AgentRecovered, $"Проверка {profile.Name}: {result.Message}",
                result.Ok ? EventSeverity.Info : EventSeverity.Warning, byUser: true);
        });
        return new { result.Ok, result.Availability, result.Message, result.ToolVersion, result.AuthMode, result.Capabilities };
    }

    private static bool SameEndpoint(ProviderProfile? old, Dictionary<string, string> settings) =>
        old is not null && old.Settings.GetValueOrDefault("baseUrl") == settings.GetValueOrDefault("baseUrl")
        && old.Settings.GetValueOrDefault("executable") == settings.GetValueOrDefault("executable");

    private static object ToDto(ProviderProfile p) => new
    {
        p.Id, p.ProviderId, p.Name, p.Settings, hasSecret = p.SecretRef is not null, p.MaxConcurrency, p.IsConfirmed, p.Capabilities,
    };

    private static string UiKey(string key) =>
        key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? "ui." + key : throw HarnessException.Invalid("Недопустимый ключ.");
}
