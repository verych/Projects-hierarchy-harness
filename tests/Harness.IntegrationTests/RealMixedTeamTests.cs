using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Claude;
using Harness.Providers.Codex;
using Harness.Providers.OpenAiApi;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 09.6 / 14.6 / 09.30: one team on three real providers. The root runs on Claude Code, one worker on Codex
/// (owner's unisolated mode), one on the OpenAI-compatible server. Needs HH_REAL_CLAUDE, HH_REAL_CODEX and
/// HH_REAL_API with their variables; HH_PROXY is the proxy for both CLIs.
/// </summary>
public sealed class RealMixedTeamTests(ITestOutputHelper output)
{
    private static bool Enabled => new[] { "HH_REAL_CLAUDE", "HH_REAL_CODEX", "HH_REAL_API" }.All(v => Environment.GetEnvironmentVariable(v) == "1");

    [RealProviderFact("HH_REAL_MIXED")]
    public async Task RealMixed_ClaudeRoot_CodexAndServerWorkers()
    {
        Assert.True(Enabled, "нужны HH_REAL_CLAUDE, HH_REAL_CODEX и HH_REAL_API");
        var proxy = Environment.GetEnvironmentVariable("HH_PROXY") ?? "";
        var claude = new ClaudeCodeProvider();
        var codex = new CodexProvider();
        var server = new OpenAiApiProvider(_ => Environment.GetEnvironmentVariable("HH_API_KEY"));
        using var bed = new TestBed(extraProviders: [claude, codex, server]);
        var profiles = new[]
        {
            new ProviderProfile { Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "claude", IsConfirmed = true, Settings = new() { ["proxy"] = proxy } },
            new ProviderProfile { Id = Guid.NewGuid(), ProviderId = ProviderIds.Codex, Name = "codex", IsConfirmed = true,
                Settings = new() { ["proxy"] = proxy, ["isolation"] = "off", ["toolTransport"] = "json" } },
            new ProviderProfile { Id = Guid.NewGuid(), ProviderId = ProviderIds.Api, Name = "server", IsConfirmed = true, SecretRef = "key",
                Settings = new() { ["baseUrl"] = Environment.GetEnvironmentVariable("HH_API_URL") ?? "", ["model"] = Environment.GetEnvironmentVariable("HH_API_MODEL") ?? "",
                    ["connectTimeoutSeconds"] = "30", ["turnTimeoutSeconds"] = "180" } },
        };
        IAgentProvider[] adapters = [claude, codex, server];
        for (var i = 0; i < profiles.Length; i++)
        {
            var check = await adapters[i].CheckAsync(profiles[i], CancellationToken.None);
            output.WriteLine($"check {profiles[i].ProviderId}: ok={check.Ok} {check.Message}");
            Assert.True(check.Ok, check.Message);
            profiles[i].Capabilities = check.Capabilities;
        }
        bed.Store.Write(s => { foreach (var p in profiles) s.Settings.UpsertProfile(p); return 0; });

        var (team, a) = bed.BuildTeam("Codex", "Server");
        bed.Configure(a["Root"], u => u with
        {
            ProviderId = ProviderIds.Claude, ProfileId = profiles[0].Id, ModelId = "haiku", Model = new ModelSettings { ReasoningEffort = "low" },
            Run = u.Run with { MaxTurns = 8, StepTimeoutSeconds = 240 },
            Instructions = "Поручи Codex придумать имя для кота, а Server имя для собаки (два CreateChildTicket). " +
                "Прими оба отчёта AcceptResult и сдай SubmitReport с обоими именами.",
        });
        bed.Configure(a["Codex"], u => u with
        {
            ProviderId = ProviderIds.Codex, ProfileId = profiles[1].Id, ModelId = Environment.GetEnvironmentVariable("HH_CODEX_MODEL") is { Length: > 0 } m ? m : "gpt-6-astra",
            Model = new ModelSettings { ReasoningEffort = "low" }, Run = u.Run with { MaxTurns = 4, StepTimeoutSeconds = 240 },
            Instructions = "Придумай одно имя и сразу сдай SubmitReport. Ничего не запускай.",
        });
        bed.Configure(a["Server"], u => u with
        {
            ProviderId = ProviderIds.Api, ProfileId = profiles[2].Id, ModelId = profiles[2].Settings["model"], Run = u.Run with { MaxTurns = 4, StepTimeoutSeconds = 180 },
            Instructions = "Придумай одно имя и сразу сдай SubmitReport.",
        });
        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Имена питомцев", "Нужны имена для кота и собаки.", "Два имени в отчёте"));
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(12);
        while (DateTime.UtcNow < until && bed.Ticket(root.Id).Status is not (TicketStatus.Review or TicketStatus.Blocked or TicketStatus.Failed))
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
            await Task.Delay(200);
        }
        foreach (var e in bed.Store.Read(s => s.Events.Query(new Core.Data.EventQuery { AfterSequence = 0, Limit = 400, MaxDetail = EventDetail.Detailed })))
            output.WriteLine($"{e.Sequence} {e.Type} {e.Summary}");
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        var children = bed.Store.Read(s => s.Tickets.ListChildren(root.Id));
        Assert.Equal(2, children.Count);
        Assert.All(children, t => Assert.Equal(TicketStatus.Done, t.Status));
        var byProvider = bed.Store.Read(s => children.Select(t => s.Runs.ListByTicket(t.Id).First()).Select(r => Core.Context.AgentSnapshot.Parse(r.ConfigSnapshotJson).ProviderId).ToList());
        Assert.Contains(ProviderIds.Codex, byProvider);
        Assert.Contains(ProviderIds.Api, byProvider);
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);
    }
}
