using System.Text.Json;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.OpenAiApi;
using Xunit.Abstractions;

namespace Harness.IntegrationTests;

/// <summary>
/// Smoke against a real OpenAI-compatible server (stage 23). Runs only with HH_REAL_API=1; HH_API_URL (.../v1),
/// HH_API_MODEL and HH_API_KEY describe the endpoint. Spends real requests, so it makes three small model calls:
/// a plain structured answer and one fs_read round executed by Core.
/// </summary>
public sealed class RealApiSmokeTests(ITestOutputHelper output) : IDisposable
{
    private const string Marker = "API-REAL-7319";
    private readonly TestBed _bed = new(withTools: true);

    public void Dispose() => _bed.Dispose();

    private static ProviderProfile Profile() => new()
    {
        Id = Guid.NewGuid(), ProviderId = ProviderIds.Api, Name = "api smoke", IsConfirmed = true, SecretRef = "api-smoke",
        Settings = new()
        {
            ["baseUrl"] = Environment.GetEnvironmentVariable("HH_API_URL") ?? "",
            ["model"] = Environment.GetEnvironmentVariable("HH_API_MODEL") ?? "",
            ["toolTransport"] = "http", ["connectTimeoutSeconds"] = "30", ["turnTimeoutSeconds"] = "180",
        },
    };

    private static OpenAiApiProvider Provider() => new(_ => Environment.GetEnvironmentVariable("HH_API_KEY"));

    private static ProviderTurnRequest Request(ProviderProfile profile, string text) => new()
    {
        AgentId = Guid.NewGuid(), RunId = Guid.NewGuid(), Profile = profile, ModelId = profile.Settings["model"],
        SystemPrompt = "Ты сотрудник в тестовом прогоне. Отвечай коротко, только JSON по схеме.",
        Messages = [new ProviderMessage("user", text)], ResponseSchemaJson = Core.Context.AgentProtocol.ResponseSchema,
        Settings = new ModelSettings { MaxOutputTokens = 2048 }, Timeout = TimeSpan.FromMinutes(3),
    };

    [RealProviderFact("HH_REAL_API")]
    public async Task RealApi_Check_PlainAnswer_AndToolRound()
    {
        var api = Provider();
        var profile = Profile();
        var check = await api.CheckAsync(profile, CancellationToken.None);
        output.WriteLine($"check: ok={check.Ok} auth={check.AuthMode} server={check.ToolVersion} msg={check.Message}");
        Assert.True(check.Ok, check.Message);

        var plain = await api.RunTurnAsync(Request(profile, "Задача: ответь заметкой 'готов', без команд."), null, CancellationToken.None);
        output.WriteLine($"plain: ok={plain.Success} usage={plain.Usage} out={plain.OutputJson} fail={plain.Failure?.Evidence}");
        Assert.True(plain.Success, plain.Failure?.Evidence);
        Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(plain.OutputJson!).RootElement.ValueKind);

        var work = Path.Combine(_bed.Root, "work");
        Directory.CreateDirectory(work);
        var file = Path.Combine(work, "notes.txt");
        File.WriteAllText(file, Marker);
        var (team, agents) = _bed.BuildTeam();
        _bed.Store.Write(s =>
        {
            s.Settings.UpsertPolicy(new PermissionPolicy { AgentId = agents["Root"].Id, Version = 1, Folders = [new FolderRule(work, Access.Allow, Access.Deny, Access.Deny)] });
            return 0;
        });
        var ctx = _bed.ActAs(agents["Root"], _bed.StartTask(team));
        var session = _bed.Runtime.Tools.OpenSession(ctx.Run.Id, TimeSpan.FromMinutes(5));
        var withTools = Request(profile, $"Прочитай файл {file} инструментом fs_read и перепиши его содержимое в заметку.")
            with { AgentId = ctx.Agent.Id, RunId = ctx.Run.Id, Tools = session, ToolTransport = "http" };
        var tool = await api.RunTurnAsync(withTools, null, CancellationToken.None);
        output.WriteLine($"tool: ok={tool.Success} usage={tool.Usage} out={tool.OutputJson} fail={tool.Failure?.Evidence}");
        Assert.True(tool.Success, tool.Failure?.Evidence);
        var invocation = Assert.Single(_bed.Store.Read(s => s.Tools.ListInvocations(ctx.Agent.Id, ctx.Run.Id, 10)));
        Assert.StartsWith($"api:{ctx.Run.Id:N}:", invocation.CommandId);
        Assert.Contains(Marker, tool.OutputJson);
    }

    /// <summary>
    /// Plan 07.5: a real assignment in a team of root, manager and two workers on the server: delegation,
    /// a question to the parent and its answer, reports, acceptance of the children and Review of the root.
    /// </summary>
    [RealProviderFact("HH_REAL_API")]
    public async Task RealApi_FourAgentTeam_DelegatesAsksReportsAccepts()
    {
        var profile = Profile();
        profile.Settings["toolTransport"] = "json";
        var api = Provider();
        using var bed = new TestBed(extraProviders: [api]);
        var check = await api.CheckAsync(profile, CancellationToken.None);
        Assert.True(check.Ok, check.Message);
        profile.Capabilities = check.Capabilities;
        bed.Store.Write(s => { s.Settings.UpsertProfile(profile); return 0; });
        var (team, a) = bed.BuildTeam("Lead/Cat", "Lead/Dog");
        var instructions = new Dictionary<string, string>
        {
            ["Root"] = "Поручи всю задачу руководителю Lead одним CreateChildTicket. Если Lead задаст вопрос, ответь SendChildMessage: " +
                "\"Формат: одно слово на русском\". Когда Lead сдаст отчёт, прими его AcceptResult и сдай итог SubmitReport.",
            ["Lead"] = "Сначала задай руководителю один вопрос SendParentMessage kind=Question про формат имён и жди ответа. " +
                "После ответа поручи Cat придумать имя для кота, а Dog имя для собаки (два CreateChildTicket). " +
                "Прими оба отчёта AcceptResult и сдай SubmitReport с обоими именами.",
            ["Cat"] = "Придумай имя для кота в нужном формате и сразу сдай SubmitReport.",
            ["Dog"] = "Придумай имя для собаки в нужном формате и сразу сдай SubmitReport.",
        };
        foreach (var (name, text) in instructions)
            bed.Configure(a[name], u => u with
            {
                ProviderId = ProviderIds.Api, ProfileId = profile.Id, ModelId = profile.Settings["model"], Instructions = text,
                RoleDescription = name, Run = u.Run with { MaxTurns = 8, StepTimeoutSeconds = 180 },
            });
        var root = bed.Runtime.Runs.StartTask(team.Id, new Core.Tickets.NewTicket("Имена питомцев", "Нужны имена для кота и собаки.", "Два имени в отчёте"));
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(10);
        while (DateTime.UtcNow < until && bed.Ticket(root.Id).Status is not (TicketStatus.Review or TicketStatus.Blocked or TicketStatus.Failed))
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
            await Task.Delay(200);
        }
        foreach (var e in bed.Store.Read(s => s.Events.Query(new Core.Data.EventQuery { AfterSequence = 0, Limit = 400, MaxDetail = EventDetail.Detailed })))
            output.WriteLine($"{e.Sequence} {e.Type} {e.Summary}");
        output.WriteLine($"calls to the server: {bed.Store.Read(s => a.Values.Sum(x => s.Runs.ListByAgent(x.Id, 50).Sum(r => r.Turns)))}");
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        var leadTicket = Assert.Single(bed.Store.Read(s => s.Tickets.ListChildren(root.Id)));
        var workers = bed.Store.Read(s => s.Tickets.ListChildren(leadTicket.Id));
        Assert.Equal(2, workers.Count);
        Assert.All(workers, t => Assert.Equal(TicketStatus.Done, t.Status));
        Assert.Equal(TicketStatus.Done, bed.Ticket(leadTicket.Id).Status);
        var leadMessages = bed.Store.Read(s => s.Messages.ListByTicket(leadTicket.Id));
        Assert.Contains(leadMessages, m => m.Kind == MessageKind.Question);
        Assert.Contains(leadMessages, m => m.Kind == MessageKind.Answer);
        bed.Runtime.Runs.AcceptRoot(root.Id, "");
        Assert.Equal(TicketStatus.Done, bed.Ticket(root.Id).Status);
        output.WriteLine("report: " + bed.Ticket(root.Id).ResultText);
    }
}
