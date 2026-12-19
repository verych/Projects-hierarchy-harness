using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Claude;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Account smoke for stage 09 (spends real subscription limits). Runs only with HH_REAL_CLAUDE=1;
/// HH_PROXY sets an explicit proxy for the CLI. Without the variable the test returns immediately and
/// that means "не проверено", never "пройдено".
/// </summary>
public sealed class RealClaudeSmokeTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("HH_REAL_CLAUDE") == "1";

    private static ProviderProfile Profile() => new()
    {
        Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "claude smoke", IsConfirmed = true, MaxConcurrency = 2,
        Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "" },
    };

    [RealProviderFact("HH_REAL_CLAUDE")]
    public async Task RealClaude_TwoLevelTask_ResumeAndCancel()
    {
        if (!Enabled)
            return;
        var claude = new ClaudeCodeProvider();
        var profile = Profile();
        var check = await claude.CheckAsync(profile, CancellationToken.None);
        output.WriteLine($"check: ok={check.Ok} version={check.ToolVersion} auth={check.AuthMode} msg={check.Message}");
        Assert.True(check.Ok, check.Message);
        profile.Capabilities = check.Capabilities;

        using var bed = new TestBed(extraProviders: [claude]);
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });
        var (team, a) = bed.BuildTeam("Dev");
        foreach (var name in new[] { "Root", "Dev" })
            bed.Configure(a[name], u => u with
            {
                ProviderId = ProviderIds.Claude, ProfileId = profile.Id, ModelId = "haiku",
                Model = new ModelSettings { ReasoningEffort = "low" }, Run = u.Run with { MaxTurns = 6, StepTimeoutSeconds = 180 },
                RoleDescription = name == "Dev" ? "Пишет короткие ответы" : "Руководитель",
                Instructions = name == "Root"
                    ? "Поручи задачу своему подчинённому одним CreateChildTicket, дождись отчёта, прими его и сдай итог. Секретное слово руководителя: OWL-ROOT-7."
                    : "Выполни задачу сам и сразу сдай SubmitReport с коротким результатом.",
            });
        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket(
            "Придумай название для кота", "Нужно одно короткое имя для рыжего кота.", "Одно имя в отчёте"));
        await DrainReal(bed, () => bed.Ticket(root.Id).Status is TicketStatus.Review or TicketStatus.Blocked, TimeSpan.FromMinutes(8));

        foreach (var e in bed.Store.Read(s => s.Events.Query(new Core.Data.EventQuery { AfterSequence = 0, Limit = 200, MaxDetail = EventDetail.Detailed })))
            output.WriteLine($"{e.Sequence} {e.Type} {e.Summary}");
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        var sessions = bed.Store.Read(s => s.Runs.ListSessions(a["Root"].Id).Concat(s.Runs.ListSessions(a["Dev"].Id)).ToList());
        Assert.Equal(sessions.Count, sessions.Select(s => s.ProviderSessionId).Distinct().Count());
        Assert.Contains(sessions, s => s.AgentId == a["Root"].Id && s.LastSentEntryId > 0);
        var devHistory = bed.Store.Read(s => s.History.List(a["Dev"].Id, 0, 500));
        Assert.DoesNotContain(devHistory, h => h.Content.Contains("OWL-ROOT-7"));
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);

        // Cancel of a live CLI call: confirmed stop of the process tree.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var cancelled = await claude.RunTurnAsync(new ProviderTurnRequest
        {
            AgentId = Guid.NewGuid(), RunId = Guid.NewGuid(), Profile = profile, ModelId = "haiku",
            SystemPrompt = "Ты тестовый агент.", Messages = [new ProviderMessage("user", "Напиши длинный рассказ о море на 2000 слов в поле note.")],
            ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema, WorkingDirectory = Path.Combine(bed.Root, "cancel-agent"),
        }, null, cts.Token);
        output.WriteLine($"cancel: success={cancelled.Success} stopConfirmed={cancelled.StopConfirmed} evidence={cancelled.Failure?.Evidence}");
        Assert.True(cancelled.StopConfirmed);
    }

    /// <summary>
    /// Plan 26.5: two real Claude turns at the same time, each employee through its own proxy (both chained to HH_PROXY).
    /// Each proxy sees its own tunnels, and both answers arrive.
    /// </summary>
    [RealProviderFact("HH_REAL_CLAUDE")]
    public async Task RealClaude_TwoEmployees_TwoProxies_AtTheSameTime()
    {
        var upstream = Environment.GetEnvironmentVariable("HH_PROXY");
        using var first = new TestProxy(upstream: upstream);
        using var second = new TestProxy(upstream: upstream);
        var claude = new ClaudeCodeProvider();
        var profile = Profile();
        Assert.True((await claude.CheckAsync(profile, CancellationToken.None)).Ok);
        var root = Path.Combine(Path.GetTempPath(), "hh-two-proxies", Guid.NewGuid().ToString("N"));
        Task<ProviderTurnResult> Turn(TestProxy proxy, string word) => claude.RunTurnAsync(new ProviderTurnRequest
        {
            AgentId = Guid.NewGuid(), RunId = Guid.NewGuid(), Profile = profile, ModelId = "haiku", Settings = new ModelSettings { ReasoningEffort = "low" },
            SystemPrompt = "Ты тестовый агент. Отвечай JSON по схеме.", Messages = [new ProviderMessage("user", $"Напиши в note слово {word}.")],
            ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema, WorkingDirectory = Path.Combine(root, word),
            Network = new EffectiveNetwork(NetworkMode.CustomHttpProxy, "сотрудник") { ProxyUrl = proxy.Url, SafeProxy = proxy.Url },
        }, null, CancellationToken.None);
        try
        {
            var results = await Task.WhenAll(Turn(first, "ALPHA-1"), Turn(second, "BETA-2"));
            foreach (var r in results)
                output.WriteLine($"turn: success={r.Success} out={r.OutputJson} fail={r.Failure?.Evidence}");
            output.WriteLine("proxy 1: " + string.Join(" | ", first.Requests));
            output.WriteLine("proxy 2: " + string.Join(" | ", second.Requests));
            Assert.All(results, r => Assert.True(r.Success, r.Failure?.Evidence));
            Assert.Contains("ALPHA-1", results[0].OutputJson);
            Assert.Contains("BETA-2", results[1].OutputJson);
            Assert.Contains(first.Requests, r => r.StartsWith("CONNECT", StringComparison.Ordinal));
            Assert.Contains(second.Requests, r => r.StartsWith("CONNECT", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static async Task DrainReal(TestBed bed, Func<bool> done, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until && !done())
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
            await Task.Delay(200);
        }
    }
}
