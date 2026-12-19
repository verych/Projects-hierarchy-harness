using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Claude;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Plan 16.5-16.8: Claude Code through the MCP bridge on the real CLI (spends subscription limits).
/// Runs only with HH_REAL_CLAUDE=1, HH_PROXY sets the CLI proxy. Without the variable nothing is checked,
/// which means "не проверено", never "пройдено".
/// </summary>
public sealed class RealClaudeMcpSmokeTests(ITestOutputHelper output)
{
    private static bool Enabled => Environment.GetEnvironmentVariable("HH_REAL_CLAUDE") == "1";

    [RealProviderFact("HH_REAL_CLAUDE")]
    public async Task RealClaude_VerifiesBridge_ThenReadsFileThroughMcp()
    {
        if (!Enabled)
            return;
        using var bed = new TestBed(bridge: true, withTools: true, extraProviders: [new ClaudeCodeProvider()]);
        var claude = (ClaudeCodeProvider)bed.Runtime.Providers.Get(ProviderIds.Claude)!;
        var profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "claude mcp smoke", IsConfirmed = true, MaxConcurrency = 2,
            Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "", ["toolTransport"] = "mcp" },
        };
        var check = await claude.CheckAsync(profile, CancellationToken.None);
        output.WriteLine($"check: ok={check.Ok} version={check.ToolVersion} auth={check.AuthMode}");
        Assert.True(check.Ok, check.Message);
        profile.Capabilities = check.Capabilities;
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });

        var work = Path.Combine(bed.Root, "project");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "secret.txt"), "Кодовое слово: HERON-42");
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with
        {
            ProviderId = ProviderIds.Claude, ProfileId = profile.Id, ModelId = "haiku", Model = new ModelSettings { ReasoningEffort = "low" },
            Run = u.Run with { MaxTurns = 6, StepTimeoutSeconds = 180 },
            Instructions = $"Прочитай файл {Path.Combine(work, "secret.txt")} инструментом fs_read и сдай кодовое слово из него через SubmitReport.",
        });
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, Folders = [new FolderRule(work, Access.Allow, Access.Deny, Access.Deny)],
            });
            return 0;
        });

        // 16.5/16.8: the bridge is admitted only after "Проверить ограничения" passed for this CLI version.
        var before = bed.Runtime.ToolModes.Status(a["Root"].Id);
        Assert.Equal("json", before.Admitted.Transport);
        var report = await bed.Runtime.ToolModes.CheckAsync(a["Root"].Id, CancellationToken.None);
        foreach (var e in report.Evidence)
        {
            output.WriteLine($"evidence {e.Transport}: {e.Status} cli={e.CliVersion} tools=[{string.Join(", ", e.ObservedTools)}]");
            foreach (var c in e.Checks)
                output.WriteLine($"  {(c.Passed ? "OK  " : "FAIL")} {c.Name}: {c.Detail}");
        }
        Assert.All(report.Evidence, e => Assert.Equal(EvidenceStatus.Verified, e.Status));
        Assert.Equal("mcp", report.Admitted.Transport);

        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Кодовое слово", "Нужно кодовое слово из файла.", "Слово в отчёте"));
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(6);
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
        Assert.Contains("HERON-42", bed.Ticket(root.Id).ResultText);
        Assert.Contains(tools, t => t.Tool == "fs_read" && t.State == ToolInvocationState.Completed && t.CommandId!.StartsWith("mcp:toolu_"));
        Assert.All(bed.Store.Read(s => s.ToolModes.ListOpenBindings()), b => Assert.Fail("binding left open: " + b.Id));
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);
    }

    /// <summary>
    /// Plan 20 on the real CLI: fs_write with Ask inside a Claude turn returns ApprovalRequired, the turn ends and
    /// the run waits without a slot; nothing changes before the click; after it Core writes the stored arguments
    /// and the next turn only sees the result. One write, the approval used once.
    /// </summary>
    [RealProviderFact("HH_REAL_CLAUDE")]
    public async Task RealClaude_AskWrite_WaitsWithoutSlot_CoreWritesAfterApproval()
    {
        if (!Enabled)
            return;
        using var bed = new TestBed(bridge: true, withTools: true, extraProviders: [new ClaudeCodeProvider()]);
        var claude = (ClaudeCodeProvider)bed.Runtime.Providers.Get(ProviderIds.Claude)!;
        var profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "claude mcp approval", IsConfirmed = true, MaxConcurrency = 2,
            Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "", ["toolTransport"] = "mcp" },
        };
        profile.Capabilities = (await claude.CheckAsync(profile, CancellationToken.None)).Capabilities;
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });
        var work = Path.Combine(bed.Root, "project");
        Directory.CreateDirectory(work);
        var config = Path.Combine(work, "config.txt");
        File.WriteAllText(config, "original");
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with
        {
            ProviderId = ProviderIds.Claude, ProfileId = profile.Id, ModelId = "haiku", Model = new ModelSettings { ReasoningEffort = "low" },
            Run = u.Run with { MaxTurns = 8, StepTimeoutSeconds = 180 },
            Instructions = $"Узнай версию файла {config} инструментом fs_stat, затем запиши в него ровно текст approved-by-user " +
                "инструментом fs_write с этим expectedVersion. Если ответ ApprovalRequired, закончи ход и жди: ядро само выполнит запись. " +
                "Когда увидишь результат записи, сдай отчёт через SubmitReport со словом ЗАПИСАНО.",
        });
        bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, Folders = [new FolderRule(work, Access.Allow, Access.Ask, Access.Deny)],
            });
            return 0;
        });
        var report = await bed.Runtime.ToolModes.CheckAsync(a["Root"].Id, CancellationToken.None);
        Assert.Equal("mcp", report.Admitted.Transport);
        output.WriteLine("tools: " + string.Join(", ", report.Admitted.Tools));

        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Запись", "Записать config.txt.", "Отчёт о записи"));
        async Task Drive(Func<bool> done, TimeSpan limit)
        {
            var until = DateTime.UtcNow + limit;
            while (DateTime.UtcNow < until && !done())
            {
                bed.Runtime.Scheduler.RunOnce();
                await bed.Runtime.Scheduler.WhenIdleAsync();
                await Task.Delay(200);
            }
        }
        await Drive(() => bed.Runtime.Approvals.Pending().Count > 0 || bed.Ticket(root.Id).IsTerminal, TimeSpan.FromMinutes(5));
        var approval = Assert.Single(bed.Runtime.Approvals.Pending());
        output.WriteLine($"approval: {approval.Tool} {approval.Description}");
        await Drive(() => bed.Runs(a["Root"].Id).Any(r => r.Status == RunStatus.Waiting), TimeSpan.FromSeconds(60));
        Assert.Equal(RunStatus.Waiting, bed.Runs(a["Root"].Id).Single(r => !r.IsTerminal).Status); // the turn ended, no slot is held
        Assert.Equal("original", File.ReadAllText(config)); // nothing before the click

        bed.Runtime.Approvals.Decide(approval.Id, true);
        await Drive(() => bed.Ticket(root.Id).Status is TicketStatus.Review or TicketStatus.Blocked or TicketStatus.Failed, TimeSpan.FromMinutes(5));
        foreach (var e in bed.Store.Read(s => s.Events.Query(new Core.Data.EventQuery { AfterSequence = 0, Limit = 300, MaxDetail = EventDetail.Diagnostic })))
            output.WriteLine($"{e.Sequence} {e.Type} {e.Summary}");
        var writes = bed.Store.Read(s => s.Tools.ListInvocations(a["Root"].Id, null, 50)).Where(t => t.Tool == "fs_write").ToList();
        foreach (var t in writes)
            output.WriteLine($"tool {t.Tool} {t.State} id={t.CommandId}");
        Assert.Equal("approved-by-user", File.ReadAllText(config));
        Assert.Equal(ToolInvocationState.Completed, Assert.Single(writes, t => t.State == ToolInvocationState.Completed).State);
        Assert.Equal(ApprovalState.Used, bed.Store.Read(s => s.Tools.GetApproval(approval.Id))!.State);
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);
    }

    [RealProviderFact("HH_REAL_CLAUDE")]
    public async Task RealClaude_ResumeWithBridge_CancelAndBridgeLoss()
    {
        if (!Enabled)
            return;
        using var bed = new TestBed(bridge: true, withTools: true, extraProviders: [new ClaudeCodeProvider()]);
        var claude = (ClaudeCodeProvider)bed.Runtime.Providers.Get(ProviderIds.Claude)!;
        var profile = new ProviderProfile
        {
            Id = Guid.NewGuid(), ProviderId = ProviderIds.Claude, Name = "claude mcp resume", IsConfirmed = true, MaxConcurrency = 2,
            Settings = new() { ["proxy"] = Environment.GetEnvironmentVariable("HH_PROXY") ?? "", ["toolTransport"] = "mcp" },
        };
        profile.Capabilities = (await claude.CheckAsync(profile, CancellationToken.None)).Capabilities;
        var work = Path.Combine(bed.Root, "project");
        Directory.CreateDirectory(work);
        File.WriteAllText(Path.Combine(work, "first.txt"), "Первое слово: LARK-11");
        File.WriteAllText(Path.Combine(work, "second.txt"), "Второе слово: PIKE-22");
        var (team, a) = bed.BuildTeam();
        bed.Store.Write(s =>
        {
            s.Settings.UpsertProfile(profile);
            s.Settings.UpsertPolicy(new PermissionPolicy
            {
                AgentId = a["Root"].Id, Version = 1, Folders = [new FolderRule(work, Access.Allow, Access.Deny, Access.Deny)],
            });
            return 0;
        });
        var ctx = bed.ActAs(a["Root"], bed.StartTask(team));
        var sessionId = Guid.NewGuid().ToString();

        async Task<ProviderTurnResult> Turn(string text, bool resume, TimeSpan? cancelAfter = null)
        {
            using var session = bed.Runtime.Tools.OpenSession(ctx.Run.Id, TimeSpan.FromMinutes(10));
            using var binding = bed.Runtime.Bridge!.Bind(session, resume ? sessionId : null);
            using var cts = new CancellationTokenSource(cancelAfter ?? TimeSpan.FromMinutes(4));
            var result = await claude.RunTurnAsync(new ProviderTurnRequest
            {
                AgentId = a["Root"].Id, RunId = ctx.Run.Id, Profile = profile, ModelId = "haiku", Settings = new ModelSettings { ReasoningEffort = "low" },
                SystemPrompt = "Ты тестовый агент. Файлы читай только инструментом fs_read харнеса. Отвечай JSON по схеме, слова пиши в note.",
                Messages = [new ProviderMessage("user", text)], NewMessages = [new ProviderMessage("user", text)],
                ResumeSessionId = resume ? sessionId : null, NewSessionId = resume ? null : sessionId,
                ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema, WorkingDirectory = Path.Combine(bed.Root, "agent"),
                Tools = session, ToolTransport = "mcp", Mcp = binding.Launch,
                // Since plan 26 the route comes with the request (the scheduler resolves it); a direct adapter call sets it itself.
                Network = Environment.GetEnvironmentVariable("HH_PROXY") is { Length: > 0 } proxy
                    ? new EffectiveNetwork(NetworkMode.CustomHttpProxy, "тест") { ProxyUrl = proxy, SafeProxy = proxy }
                    : EffectiveNetwork.Direct,
            }, null, cts.Token);
            output.WriteLine($"turn: success={result.Success} stop={result.StopConfirmed} out={result.OutputJson} fail={result.Failure?.Evidence}");
            return result;
        }

        // 16.6: resume of the own session keeps working with a fresh binding of the next turn.
        var first = await Turn($"Прочитай {Path.Combine(work, "first.txt")} и запомни слово. В note напиши только OK.", resume: false);
        Assert.True(first.Success);
        var second = await Turn($"Прочитай {Path.Combine(work, "second.txt")}. В note напиши оба слова: из прошлого файла и из этого.", resume: true);
        Assert.True(second.Success);
        Assert.Contains("LARK-11", second.OutputJson);
        Assert.Contains("PIKE-22", second.OutputJson);

        // Bridge loss while Core executes: the model is told the outcome is unknown, Core still journals the truth.
        using var entered = new SemaphoreSlim(0);
        using var release = new SemaphoreSlim(0);
        bed.Gateway!.BeforeSideEffect = _ =>
        {
            entered.Release();
            release.Wait(TimeSpan.FromSeconds(60));
        };
        var lossTurn = Task.Run(() => Turn($"Прочитай {Path.Combine(work, "first.txt")} ещё раз и в note напиши результат вызова.", resume: true));
        Assert.True(await entered.WaitAsync(TimeSpan.FromMinutes(2)));
        foreach (var b in bed.Store.Read(s => s.ToolModes.ListOpenBindings()))
            bed.Runtime.Bridge!.Revoke(b.Id, "тест: обрыв моста");
        release.Release();
        var lost = await lossTurn;
        Assert.True(lost.StopConfirmed);
        bed.Gateway.BeforeSideEffect = null;

        // Cancel of a live turn that waits inside a tool call: the whole CLI tree stops, the read never happened.
        bed.Gateway.BeforeSideEffect = _ => Thread.Sleep(TimeSpan.FromSeconds(30));
        var cancelled = await Turn($"Прочитай {Path.Combine(work, "second.txt")}.", resume: true, cancelAfter: TimeSpan.FromSeconds(25));
        Assert.True(cancelled.StopConfirmed);
        foreach (var t in bed.Store.Read(s => s.Tools.ListInvocations(a["Root"].Id, null, 20)))
            output.WriteLine($"tool {t.Tool} {t.State} {t.CommandId} {t.ResultSummary}");
        Assert.All(bed.Store.Read(s => s.ToolModes.ListOpenBindings()), b => Assert.Fail("binding left open: " + b.Id));
    }
}
