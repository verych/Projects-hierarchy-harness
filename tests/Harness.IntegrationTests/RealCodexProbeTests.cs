using Harness.Core.Model;
using Harness.Providers.Codex;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 22: the installed Codex CLI with the D0 broker profile and the probe bridge (spends a ChatGPT
/// subscription request). Runs only with HH_REAL_CODEX=1. The expected honest result is "not admitted"
/// with the concrete native tools as evidence; an empty self-report would still not admit it.
/// </summary>
public sealed class RealCodexProbeTests(ITestOutputHelper output)
{
    [RealProviderFact("HH_REAL_CODEX")]
    public async Task RealCodex_BrokerProfile_RecordsActualToolSet()
    {
        if (Environment.GetEnvironmentVariable("HH_REAL_CODEX") != "1")
            return;
        var codex = new CodexProvider();
        using var bed = new TestBed(bridge: true, withTools: true, extraProviders: [codex]);
        var profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Codex, Name = "codex probe", IsConfirmed = true,
            Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "" },
        };
        var check = await codex.CheckAsync(profile, CancellationToken.None);
        output.WriteLine($"check: {check.Message}");
        profile.Capabilities = check.Capabilities;
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });
        var (_, agents) = bed.BuildTeam();
        bed.Configure(agents["Root"], u => u with { ProviderId = ProviderIds.Codex, ProfileId = profile.Id, ModelId = check.Capabilities!.Models[0].Id });
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = agents["Root"].Id, Version = 1, Folders = [new FolderRule(bed.Root, Access.Allow, Access.Deny, Access.Deny)],
            });
            return 0;
        });
        var report = await bed.Runtime.ToolModes.CheckAsync(agents["Root"].Id, CancellationToken.None);
        foreach (var e in report.Evidence)
        {
            output.WriteLine($"evidence {e.Transport}: {e.Status} cli={e.CliVersion} tools=[{string.Join(", ", e.ObservedTools)}]");
            foreach (var c in e.Checks)
                output.WriteLine($"  {(c.Passed ? "OK  " : "FAIL")} {c.Name}: {c.Detail}");
        }
        output.WriteLine("admitted: " + (report.Admitted.Blocker ?? report.Admitted.Explanation));
        Assert.NotNull(report.Admitted.Blocker);
        Assert.All(report.Evidence, e => Assert.NotEqual(EvidenceStatus.Verified, e.Status));
    }
}
