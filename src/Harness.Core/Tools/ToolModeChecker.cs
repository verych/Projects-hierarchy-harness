using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Runtime;

namespace Harness.Core.Tools;

/// <summary>Requested and actually admitted tool mode of one employee with the evidence behind it.</summary>
public sealed record ToolModeReport(ExecutionMode Requested, AdmittedTools Admitted, string ProviderId, string? CliVersion,
    IReadOnlyList<ToolModeEvidence> Evidence);

/// <summary>
/// "Проверить ограничения" (plan 17.4): runs the adapter's own negative checks for the transports the
/// employee can use and stores the evidence for this CLI version and configuration. Adapters without a
/// process (HTTP, test) are verified by construction and say so; nothing is ever shown as protected
/// without a passed check.
/// </summary>
public sealed class ToolModeChecker(IHarnessStore store, RuntimeLog log, ProviderRegistry providers, ToolBroker broker,
    Func<string, bool> shellAdmitted, Bridge.BrokerHost? bridge)
{
    public ToolModeReport Status(Guid agentId) => store.Read(s => Report(s, agentId));

    public async Task<ToolModeReport> CheckAsync(Guid agentId, CancellationToken ct)
    {
        var (agent, profile, provider, policy, admitted) = store.Read(s =>
        {
            var a = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
            var p = providers.ResolveProfile(s, a) ?? throw HarnessException.Invalid("Для сотрудника не выбран профиль подключения.");
            var pr = providers.Get(a.ProviderId) ?? throw HarnessException.Invalid("Адаптер провайдера не найден.");
            var policy = s.Settings.GetPolicy(agentId);
            return (a, p, pr, policy, Admit(s, a, p, pr, policy));
        });
        var caps = provider.GetCapabilities(profile);
        var results = new List<ToolModeEvidence>();
        foreach (var transport in caps.ToolTransports.DefaultIfEmpty(ToolAdmission.Json))
        {
            if (provider is IToolModeVerifier verifier)
            {
                var tools = admitted.Tools.Where(t => ToolCatalog.All.Any(d => d.Name == t)).DefaultIfEmpty("fs_read").ToList();
                using var probe = transport == ToolAdmission.Mcp && bridge is not null && OperatingSystem.IsWindows() && bridge.IsAvailable
                    ? bridge.BindProbe(tools, TimeSpan.FromMinutes(3)) : null;
                results.Add(await verifier.VerifyAsync(profile, policy.Mode, transport, OperatingSystem.IsWindows() ? probe?.Launch : null, ct));
            }
            else
            {
                results.Add(ByConstruction(profile, provider.ProviderId, policy.Mode, transport, caps));
            }
        }
        return store.Write(s =>
        {
            foreach (var evidence in results)
                s.ToolModes.UpsertEvidence(evidence);
            log.Emit(s, new EventScope(agent.TeamId, agentId), EventTypes.ToolModeChecked,
                $"Проверка ограничений {agent.Name}: " + string.Join(", ", results.Select(r => $"{r.Transport} {r.Status}")), byUser: true,
                details: results.Select(r => new { r.Transport, status = r.Status.ToString(), r.CliVersion, failed = r.Checks.Where(c => !c.Passed).Select(c => c.Name) }));
            return Report(s, agentId);
        });
    }

    private ToolModeReport Report(IDataSession s, Guid agentId)
    {
        var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
        var policy = s.Settings.GetPolicy(agentId);
        var profile = providers.ResolveProfile(s, agent);
        var provider = providers.Get(agent.ProviderId);
        if (profile is null || provider is null)
            return new ToolModeReport(policy.Mode, AdmittedTools.Blocked(policy.Mode, "Не выбран профиль подключения."), agent.ProviderId, null, []);
        var caps = provider.GetCapabilities(profile);
        var admitted = caps.AdmissionBlocker is { } blocker ? AdmittedTools.Blocked(policy.Mode, "Адаптер не допущен: " + blocker)
            : Admit(s, agent, profile, provider, policy);
        return new ToolModeReport(policy.Mode, admitted, provider.ProviderId, caps.ToolVersion,
            s.ToolModes.ListEvidence(provider.ProviderId, profile.Id));
    }

    private AdmittedTools Admit(IDataSession s, Agent agent, ProviderProfile profile, IAgentProvider provider, PermissionPolicy policy)
    {
        var admitted = ToolAdmission.Resolve(policy, provider.GetCapabilities(profile), profile,
            t => s.ToolModes.GetEvidence(provider.ProviderId, profile.Id, policy.Mode, t), broker.Operations, shellAdmitted);
        return admitted.Transport == ToolAdmission.Mcp && !(OperatingSystem.IsWindows() && bridge?.IsAvailable == true)
            ? admitted with { Transport = ToolAdmission.Json, Explanation = "Мост MCP не установлен: инструменты идут командами в ответе." }
            : admitted;
    }

    private static ToolModeEvidence ByConstruction(ProviderProfile profile, string providerId, ExecutionMode mode, string transport,
        ProviderCapabilities caps) => new()
    {
        ProviderId = providerId, ProfileId = profile.Id, Mode = mode, Transport = transport, CliVersion = caps.ToolVersion,
        OsBuild = Environment.OSVersion.VersionString, CheckedAt = DateTime.UtcNow,
        Fingerprint = caps.TransportFingerprints.GetValueOrDefault(transport) ?? $"{transport}|{caps.AdapterVersion}",
        Status = caps.NativeToolsOff ? EvidenceStatus.Verified : EvidenceStatus.Unsupported,
        Checks =
        [
            new ToolCheck("Собственных инструментов у модели нет", caps.NativeToolsOff, caps.NativeToolsOff
                ? "адаптер без процесса CLI: модель только отвечает, действия исполняет ядро"
                : "адаптер не умеет отключать свои инструменты"),
        ],
    };
}
