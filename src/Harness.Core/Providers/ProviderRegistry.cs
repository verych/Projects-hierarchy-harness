using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Providers;

/// <summary>Finds the adapter and connection profile of an agent. No hidden fallback to another provider.</summary>
public sealed class ProviderRegistry(IEnumerable<IAgentProvider> providers)
{
    private readonly Dictionary<string, IAgentProvider> _providers = providers.ToDictionary(p => p.ProviderId);

    public IAgentProvider? Get(string providerId) => _providers.GetValueOrDefault(providerId);

    public IReadOnlyCollection<string> ProviderIds => _providers.Keys;

    /// <summary>The agent's explicit profile, or the only profile of its provider. Test provider gets a built-in one.</summary>
    public ProviderProfile? ResolveProfile(IDataSession s, Agent agent)
    {
        if (agent.ProfileId is { } id)
        {
            var p = s.Settings.GetProfile(id);
            return p is not null && p.ProviderId == agent.ProviderId ? p : null;
        }
        var candidates = s.Settings.ListProfiles().Where(p => p.ProviderId == agent.ProviderId).ToList();
        if (candidates.Count == 1)
            return candidates[0];
        if (agent.ProviderId == Model.ProviderIds.Test && candidates.Count == 0)
            return TestProfile;
        return null;
    }

    public ProviderCapabilities? Capabilities(IDataSession s, Agent agent)
    {
        var provider = Get(agent.ProviderId);
        var profile = ResolveProfile(s, agent);
        return provider is null || profile is null ? null : provider.GetCapabilities(profile);
    }

    /// <summary>Key for per-account concurrency and availability (provider + profile).</summary>
    public static string AccountKey(string providerId, Guid? profileId) => $"{providerId}:{profileId?.ToString() ?? "default"}";

    public static readonly ProviderProfile TestProfile = new()
    {
        Id = Guid.Parse("00000000-0000-0000-0000-00000000c0de"),
        ProviderId = Model.ProviderIds.Test,
        Name = "Тестовый провайдер (сценарий)",
        IsConfirmed = true,
        MaxConcurrency = 8,
    };
}
