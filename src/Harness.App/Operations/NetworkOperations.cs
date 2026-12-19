using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Network;
using Harness.Storage;

namespace Harness.App.Operations;

/// <summary>Network profiles of employees and of the application (spec 11 section E7), plus the connection check.</summary>
public sealed class NetworkOperations(HarnessRuntime rt, SecretStore secrets)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("network.get", p =>
        {
            var agentId = p.Id("agentId");
            p.NoOtherFields();
            return rt.Store.Read(s =>
            {
                var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
                var settings = NetworkProfiles.ForAgent(s, agentId);
                var effective = NetworkProfiles.Resolve(settings, rt.Providers.ResolveProfile(s, agent), NetworkProfiles.ForApp(s), null);
                return new
                {
                    settings = settings with { CredentialRef = null }, hasCredential = settings.CredentialRef is not null,
                    effective = new { mode = effective.Mode.ToString(), effective.Source, proxy = effective.SafeProxy, effective.NoProxy },
                    app = NetworkProfiles.ForApp(s) with { CredentialRef = null },
                };
            });
        });
        d.Register("network.save", p =>
        {
            var agentId = p.Id("agentId");
            var draft = Read(p);
            var credential = p.OptStr("credential", 500);
            var clear = p.OptBool("clearCredential", false);
            p.NoOtherFields();
            return rt.Store.Write(s =>
            {
                var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
                var current = NetworkProfiles.ForAgent(s, agentId);
                var reference = clear ? null : current.CredentialRef;
                if (clear && current.CredentialRef is { } old)
                    secrets.Delete(old);
                if (!string.IsNullOrEmpty(credential))
                {
                    reference = secrets.Save(credential, reference);
                    foreach (var part in credential.Split(':', 2))
                        rt.Masker.Register(part);
                }
                NetworkProfiles.SetForAgent(s, agentId, draft with { CredentialRef = draft.Mode == NetworkMode.CustomHttpProxy ? reference : null });
                rt.Log.Emit(s, new Core.Runtime.EventScope(agent.TeamId, agentId), EventTypes.TeamChanged,
                    $"Изменён сетевой профиль {agent.Name}: {draft.Mode}; применится со следующего запуска", byUser: true,
                    details: new { mode = draft.Mode.ToString(), draft.ProxyUrl, draft.NoProxy });
                return true;
            });
        });
        d.Register("network.saveApp", p =>
        {
            var draft = Read(p);
            p.NoOtherFields();
            return rt.Store.Write(s =>
            {
                NetworkProfiles.SetForApp(s, draft);
                rt.Log.Emit(s, new Core.Runtime.EventScope(), EventTypes.TeamChanged, $"Изменён сетевой профиль приложения: {draft.Mode}", byUser: true);
                return true;
            });
        });
        d.Register("network.check", async (p, ct) =>
        {
            var agentId = p.Id("agentId");
            p.NoOtherFields();
            var (network, profile) = rt.Store.Read(s =>
            {
                var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
                var prof = rt.Providers.ResolveProfile(s, agent) ?? throw HarnessException.Invalid("Не выбран профиль подключения.");
                return (NetworkProfiles.Resolve(NetworkProfiles.ForAgent(s, agentId), prof, NetworkProfiles.ForApp(s), rt.Secrets), prof);
            });
            var (host, port, tls) = NetworkProbe.Endpoint(profile);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var result = await NetworkProbe.CheckAsync(network, host, port, tls, timeout.Token);
            // CLI login is checked separately and spends no model request (spec 11 E5 step 3).
            var login = profile.ProviderId is ProviderIds.Claude or ProviderIds.Codex && rt.Providers.Get(profile.ProviderId) is { } provider
                ? await provider.CheckAsync(profile, timeout.Token) : null;
            return new { result.Ok, result.Code, result.Route, result.Steps, login = login is null ? null : new { login.Ok, login.Message } };
        });
    }

    private static NetworkSettings Read(Payload p) => NetworkProfiles.Validate(new NetworkSettings
    {
        Mode = Enum.Parse<NetworkMode>(p.Enum("mode", nameof(NetworkMode.Inherit), nameof(NetworkMode.System), nameof(NetworkMode.Direct),
            nameof(NetworkMode.CustomHttpProxy))),
        ProxyUrl = p.OptStr("proxyUrl", 500),
        NoProxy = p.OptStr("noProxy", 1000),
    });
}
