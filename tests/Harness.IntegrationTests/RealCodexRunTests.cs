using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Codex;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Codex in the owner's unisolated mode on the real CLI (spends subscription limits). Runs only with HH_REAL_CODEX=1;
/// HH_PROXY is the proxy to OpenAI, HH_CODEX_MODEL the model (default gpt-6-astra). Checks a whole task through the
/// scheduler with fs_read over the MCP bridge, then resume of the own Codex thread.
/// </summary>
public sealed class RealCodexRunTests(ITestOutputHelper output)
{
    private static string Model => Environment.GetEnvironmentVariable("HH_CODEX_MODEL") is { Length: > 0 } m ? m : "gpt-6-astra";

    private static ProviderProfile Profile(string transport) => new()
    {
        Id = Guid.NewGuid(), ProviderId = ProviderIds.Codex, Name = "codex smoke", IsConfirmed = true, MaxConcurrency = 2,
        Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "", ["toolTransport"] = transport, ["isolation"] = "off" },
    };

    private static EffectiveNetwork Network() => Environment.GetEnvironmentVariable("HH_PROXY") is { Length: > 0 } proxy
        ? new EffectiveNetwork(NetworkMode.CustomHttpProxy, "тест") { ProxyUrl = proxy, SafeProxy = proxy }
        : EffectiveNetwork.Direct;

    [RealProviderFact("HH_REAL_CODEX")]
    public async Task RealCodex_TaskThroughScheduler_ReadsFileOverMcp()
    {
        using var bed = new TestBed(bridge: true, withTools: true, extraProviders: [new CodexProvider()]);
        var codex = (CodexProvider)bed.Runtime.Providers.Get(ProviderIds.Codex)!;
        var profile = Profile("mcp");
        var check = await codex.CheckAsync(profile, CancellationToken.None);
        output.WriteLine($"check: ok={check.Ok} version={check.ToolVersion} auth={check.AuthMode} msg={check.Message}");
        Assert.True(check.Ok, check.Message);
        profile.Capabilities = check.Capabilities;
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });

        var work = Path.Combine(bed.Root, "project");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "secret.txt"), "Кодовое слово: OTTER-58");
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with
        {
            ProviderId = ProviderIds.Codex, ProfileId = profile.Id, ModelId = Model, Model = new ModelSettings { ReasoningEffort = "low" },
            Run = u.Run with { MaxTurns = 6, StepTimeoutSeconds = 300 },
            Instructions = $"Прочитай файл {Path.Combine(work, "secret.txt")} инструментом fs_read харнеса (MCP-сервер harness) " +
                "и сдай кодовое слово из него через SubmitReport. Свои shell-команды не используй.",
        });
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, Folders = [new FolderRule(work, Access.Allow, Access.Deny, Access.Deny)],
            });
            return 0;
        });
        var status = bed.Runtime.ToolModes.Status(a["Root"].Id);
        output.WriteLine($"admitted: {status.Admitted.Mode} {status.Admitted.Transport} blocker={status.Admitted.Blocker} {status.Admitted.Explanation}");
        Assert.Null(status.Admitted.Blocker);
        Assert.Equal("mcp", status.Admitted.Transport);

        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Кодовое слово", "Нужно кодовое слово из файла.", "Слово в отчёте"));
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(8);
        while (DateTime.UtcNow < until && bed.Ticket(root.Id).Status is not (TicketStatus.Review or TicketStatus.Blocked or TicketStatus.Failed))
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
            await Task.Delay(200);
        }
        foreach (var e in bed.Store.Read(s => s.Events.Query(new Core.Data.EventQuery { AfterSequence = 0, Limit = 300, MaxDetail = EventDetail.Diagnostic })))
            output.WriteLine($"{e.Sequence} {e.Type} {e.Summary}");
        var tools = bed.Store.Read(s => s.Tools.ListInvocations(a["Root"].Id, null, 20));
        foreach (var t in tools)
            output.WriteLine($"tool {t.Tool} {t.State} id={t.CommandId}");
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        Assert.Contains("OTTER-58", bed.Ticket(root.Id).ResultText);
        Assert.Contains(tools, t => t.Tool == "fs_read" && t.State == ToolInvocationState.Completed);
        Assert.All(bed.Store.Read(s => s.ToolModes.ListOpenBindings()), b => Assert.Fail("binding left open: " + b.Id));
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);
    }

    /// <summary>
    /// Plan 08.6 / 22.5: two AgentIds of one account at the same time with different models get their own threads;
    /// a fresh adapter instance (as after a restart of the application) resumes the first thread; a live turn is
    /// cancelled with a confirmed stop of the process tree.
    /// </summary>
    [RealProviderFact("HH_REAL_CODEX")]
    public async Task RealCodex_TwoAgentsInParallel_ResumeAfterRestart_Cancel()
    {
        var profile = Profile("json");
        var work = Path.Combine(Path.GetTempPath(), "hh-codex-two", Guid.NewGuid().ToString("N"));
        ProviderTurnRequest Request(Guid agent, string model, string text, string? resume) => new()
        {
            AgentId = agent, RunId = Guid.NewGuid(), Profile = profile, ModelId = model, Settings = new ModelSettings { ReasoningEffort = "low" },
            SystemPrompt = "Ты тестовый агент. Ничего не запускай и не читай. Отвечай только JSON {\"commands\":[],\"note\":\"...\"}.",
            Messages = [new ProviderMessage("user", text)], NewMessages = [new ProviderMessage("user", text)], ResumeSessionId = resume,
            ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema, WorkingDirectory = Path.Combine(work, agent.ToString("N")),
            Network = Network(), Timeout = TimeSpan.FromMinutes(4),
        };
        try
        {
            var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
            var results = await Task.WhenAll(
                new CodexProvider().RunTurnAsync(Request(first, Model, "Запомни слово RAVEN-14. В note напиши только OK.", null), null, CancellationToken.None),
                new CodexProvider().RunTurnAsync(Request(second, "gpt-6-luna", "Запомни слово TROUT-77. В note напиши только OK.", null), null, CancellationToken.None));
            foreach (var r in results)
                output.WriteLine($"parallel: success={r.Success} session={r.ProviderSessionId} out={r.OutputJson} fail={r.Failure?.Evidence}");
            Assert.All(results, r => Assert.True(r.Success, r.Failure?.Evidence));
            Assert.NotEqual(results[0].ProviderSessionId, results[1].ProviderSessionId);

            // A new adapter instance, as after a restart: the own thread continues, the other agent's word is not there.
            var resumed = await new CodexProvider().RunTurnAsync(
                Request(first, Model, "Какое слово я просил запомнить? Напиши его в note.", results[0].ProviderSessionId), null, CancellationToken.None);
            output.WriteLine($"resumed: success={resumed.Success} out={resumed.OutputJson}");
            Assert.True(resumed.Success, resumed.Failure?.Evidence);
            Assert.Contains("RAVEN-14", resumed.OutputJson);
            Assert.DoesNotContain("TROUT-77", resumed.OutputJson);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var cancelled = await new CodexProvider().RunTurnAsync(
                Request(Guid.NewGuid(), Model, "Напиши в note подробный рассказ о море на 3000 слов.", null), null, cts.Token);
            output.WriteLine($"cancel: success={cancelled.Success} stop={cancelled.StopConfirmed} fail={cancelled.Failure?.Evidence}");
            Assert.False(cancelled.Success);
            Assert.True(cancelled.StopConfirmed);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    [RealProviderFact("HH_REAL_CODEX")]
    public async Task RealCodex_ResumeOwnThread_RemembersPreviousTurn()
    {
        var codex = new CodexProvider();
        var profile = Profile("json");
        var work = Path.Combine(Path.GetTempPath(), "hh-codex-resume", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        var agentId = Guid.NewGuid();
        async Task<ProviderTurnResult> Turn(string text, string? resume)
        {
            var result = await codex.RunTurnAsync(new ProviderTurnRequest
            {
                AgentId = agentId, RunId = Guid.NewGuid(), Profile = profile, ModelId = Model, Settings = new ModelSettings { ReasoningEffort = "low" },
                SystemPrompt = "Ты тестовый агент. Ничего не запускай и не читай. Отвечай только JSON {\"commands\":[],\"note\":\"...\"}.",
                Messages = [new ProviderMessage("user", text)], NewMessages = [new ProviderMessage("user", text)], ResumeSessionId = resume,
                ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema, WorkingDirectory = work, Network = Network(),
                Timeout = TimeSpan.FromMinutes(4),
            }, null, CancellationToken.None);
            output.WriteLine($"turn: success={result.Success} session={result.ProviderSessionId} usage={result.Usage} out={result.OutputJson} fail={result.Failure?.Evidence}");
            return result;
        }
        try
        {
            var first = await Turn("Запомни слово MAPLE-31. В note напиши только OK.", null);
            Assert.True(first.Success, first.Failure?.Evidence);
            Assert.NotNull(first.ProviderSessionId);
            var second = await Turn("Какое слово я просил запомнить? Напиши его в note.", first.ProviderSessionId);
            Assert.True(second.Success, second.Failure?.Evidence);
            Assert.Contains("MAPLE-31", second.OutputJson);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }
}
