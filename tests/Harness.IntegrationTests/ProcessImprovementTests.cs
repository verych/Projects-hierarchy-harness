using Harness.Core.Context;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Tickets;

namespace Harness.IntegrationTests;

/// <summary>
/// Process rules after the first real team run (25.10): conditions and the team written into every ticket,
/// a plan before delegating, hierarchy rules in the prompt, facts attached to reports, tolerant priorities and
/// short ids, and a retry that tells the assignee what broke instead of repeating blindly.
/// </summary>
public sealed class ProcessImprovementTests : IDisposable
{
    private readonly TestBed _bed = new(requirePlan: true);

    public void Dispose() => _bed.Dispose();

    /// <summary>Delegating and reporting come one turn after the plan; the scripted tests move the run to its next turn.</summary>
    private void NextTurn(Core.Commands.RunContext ctx) => _bed.Store.Write(s =>
    {
        var run = s.Runs.Get(ctx.Run.Id)!;
        run.Turns++;
        s.Runs.Update(run);
        return 0;
    });

    private string AssignmentOf(Guid ticketId) =>
        _bed.Store.Read(s => s.Messages.ListByTicket(ticketId)).First(m => m.Kind == MessageKind.Assignment).Body;

    [Fact]
    public void Assignments_CarryConditions_Team_Limits_Deadline_AndNoCriteriaNote()
    {
        var (team, a) = _bed.BuildTeam("Lead/Dev");
        var root = _bed.Runtime.Runs.StartTask(team.Id, new NewTicket("Статья", "Нужна статья", ""));
        var rootText = AssignmentOf(root.Id);
        Assert.Contains(TicketWorkflow.NoCriteriaNote, rootText);
        Assert.Contains("Условия (сформированы харнесом)", rootText);
        Assert.Contains("Lead", rootText);
        Assert.Contains("SetPlan", rootText);
        Assert.Contains("в его команде: Dev", rootText); // the manager sees what its report's own team can do
        Assert.Contains("200000", rootText); // the root reports the whole result to the user

        var rootCtx = _bed.ActAs(a["Root"], root);
        Assert.True(_bed.Exec(rootCtx, "SetPlan", new { text = "поручаю Lead" }).Ok);
        NextTurn(rootCtx);
        var lead = TestBed.ResultId(_bed.Exec(rootCtx, "CreateChildTicket", new
        {
            assigneeAgentId = a["Lead"].Id, title = "Текст", description = "Написать", acceptanceCriteria = "Готово",
            priority = "high", deadline = "к 18:00",
        }));
        Assert.Equal(5, _bed.Ticket(lead).Priority);
        var leadText = AssignmentOf(lead);
        Assert.Contains("Срок: к 18:00", leadText);
        Assert.Contains("Dev", leadText);
        Assert.Contains("отчёт руководителю (SubmitReport) до 200000", leadText);
        Assert.Contains("своему руководителю", leadText);
        Assert.DoesNotContain(TicketWorkflow.NoCriteriaNote, leadText);
    }

    [Fact]
    public void Delegating_WithoutPlan_IsRefusedWithTheTeam_ThePlanReachesTheManager()
    {
        var (team, a) = _bed.BuildTeam("Writer", "Searcher");
        var root = _bed.StartTask(team);
        var ctx = _bed.ActAs(a["Root"], root);
        var refused = _bed.Exec(ctx, "CreateChildTicket", TicketFlowTests.Brief(a["Writer"].Id, "текст"));
        Assert.False(refused.Ok);
        Assert.Contains("SetPlan", refused.ResultJson);
        Assert.Contains("Searcher", refused.ResultJson);
        var plan = _bed.Exec(ctx, "SetPlan", new { plan = "Writer пишет, Searcher ищет факты параллельно", ticketId = root.Id });
        Assert.True(plan.Ok, plan.ResultJson);
        Assert.Contains("teamFacts", plan.ResultJson);
        Assert.Contains("Searcher", plan.ResultJson);
        Assert.Contains(_bed.Store.Read(s => s.Messages.ListByTicket(root.Id)),
            m => m.Kind == MessageKind.Progress && m.Body.StartsWith("[План]", StringComparison.Ordinal));
        // The same command, resent once the plan exists, is executed again rather than replaying its refusal.
        var afterPlan = _bed.Exec(ctx, "CreateChildTicket", TicketFlowTests.Brief(a["Writer"].Id, "текст"));
        Assert.True(afterPlan.Ok, afterPlan.ResultJson);
    }

    [Fact]
    public void Report_NamesTheDocumentsWrittenInTheTeamFolders_DuringTheTask()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var folder = Path.Combine(_bed.Root, "work");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "old.html"), "старое");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "old.html"), DateTime.UtcNow.AddDays(-1));
        new Core.Tools.PolicyEditor(_bed.Store, _bed.Runtime.Log, [_bed.Data.Root])
            .SaveTeamFolders(team.Id, [new Core.Tools.TeamFolder(folder, "результаты", Access.Allow, Access.Allow, Access.Deny)]);
        var root = _bed.StartTask(team);
        File.WriteAllText(Path.Combine(folder, "article.html"), "<html>статья</html>"); // written by the team's own commands
        File.WriteAllBytes(Path.Combine(folder, "photo.jpg"), [1, 2, 3]);
        var ctx = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        _bed.Store.Write(s => { _bed.Runtime.Workflow.SubmitReport(s, s.Tickets.Get(root.Id)!, a["Root"], "Статья готова.", new HashSet<Guid>()); return 0; });
        var report = _bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Last(m => m.Kind == MessageKind.Report).Body;
        Assert.Contains(Path.Combine(folder, "article.html"), report);
        Assert.DoesNotContain("old.html", report);   // not written during this task
        Assert.DoesNotContain("photo.jpg", report);  // pictures live inside the documents
    }

    [Fact]
    public void Retry_OfATicketAlreadyBackAtWork_IsANoOp()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        var rootCtx = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        _bed.Exec(rootCtx, "SetPlan", new { text = "всё поручаю Dev" });
        var child = TestBed.ResultId(_bed.Exec(rootCtx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "сборка HTML")));
        // A dependency accepted earlier in the same answer already moved it on: the retry asked next changes nothing.
        var retry = _bed.Exec(rootCtx, "RequestRetry", new { ticketId = child });
        Assert.True(retry.Ok, retry.ResultJson);
        Assert.Contains("уже снова в работе", retry.ResultJson);
        Assert.Single(_bed.Store.Read(s => s.Tickets.ListChildren(root.Id)));
    }

    [Fact]
    public void Report_OfAnEmployeeWithInstructions_IsCheckedAgainstThem_TheCheckGoesToTheManager()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        _bed.SetInstructions(a["Dev"], "Итог всегда HTML-файл с картинками внутри.");
        var root = _bed.StartTask(team);
        var rootCtx = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        _bed.Exec(rootCtx, "SetPlan", new { text = "всё поручаю Dev" });
        var child = TestBed.ResultId(_bed.Exec(rootCtx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "статья")));
        // The subordinate sees the customer's own request: a format only its manager chose does not outrank its instructions.
        Assert.Contains("Исходный запрос заказчика", AssignmentOf(child));
        var dev = _bed.ActAs(a["Dev"], _bed.Ticket(child));
        var bare = _bed.Exec(dev, "SubmitReport", new { result = "статья в article.md" });
        Assert.False(bare.Ok);
        Assert.Contains("instructionsCheck", bare.ResultJson);
        // Nested points are text too: {"требование": {"выполнено": true, "где": "..."}}.
        var check = new Dictionary<string, object> { ["итог HTML"] = new { done = true, where = "article.html" } };
        Assert.True(_bed.Exec(dev, "SubmitReport", new { result = "статья в article.html", instructionsCheck = check }, "checked").Ok);
        // The report stays the clean material; the check goes to the manager as its own note.
        var messages = _bed.Store.Read(s => s.Messages.ListByTicket(child));
        Assert.DoesNotContain("итог HTML", messages.Last(m => m.Kind == MessageKind.Report).Body);
        Assert.Contains(messages, m => m.Kind == MessageKind.Progress && m.Body.StartsWith("Сверка результата с моими личными инструкциями", StringComparison.Ordinal) && m.Body.Contains("итог HTML"));
    }

    [Fact]
    public void Plan_OfAnEmployeeWithInstructions_NamesWhatTheyRequire_AndListsAreTakenAsText()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        _bed.SetInstructions(a["Root"], "Итог всегда HTML-файл с картинками внутри.");
        var root = _bed.StartTask(team);
        var ctx = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        var bare = _bed.Exec(ctx, "SetPlan", new { text = "всё поручаю Dev" });
        Assert.False(bare.Ok);
        Assert.Contains("instructions", bare.ResultJson);
        // A list of points where a text is expected is the same text, line by line.
        Assert.True(_bed.Exec(ctx, "SetPlan", new { text = "всё поручаю Dev", instructions = new[] { "итог - HTML", "картинки внутри файла" } }, "plan-2").Ok);
        var plan = _bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Last(m => m.Body.StartsWith("[План]", StringComparison.Ordinal)).Body;
        Assert.Contains("итог - HTML\nкартинки внутри файла", plan);
        var child = _bed.Exec(ctx, "CreateChildTicket", new
        {
            assigneeAgentId = a["Dev"].Id, title = "часть", description = "сделать", acceptanceCriteria = new[] { "файл есть", "картинки есть" },
        });
        Assert.True(child.Ok, child.ResultJson);
    }

    [Fact]
    public void CommandId_FromAnEarlierRun_WithOtherContent_IsANewCommand()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        var first = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        _bed.Exec(first, "SetPlan", new { text = "всё поручаю Dev" });
        Assert.True(_bed.Exec(first, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "первая"), "w1-ticket").Ok);
        Assert.False(_bed.Exec(first, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "вторая"), "w1-ticket").Ok); // same run: a conflict
        _bed.Store.Write(s =>
        {
            var run = s.Runs.Get(first.Run.Id)!;
            run.StartedAt = s.Now.AddSeconds(1); // the next run of the same assignment started after the first command
            s.Runs.Update(run);
            return 0;
        });
        var again = _bed.Exec(first with { Run = _bed.Store.Read(s => s.Runs.Get(first.Run.Id))! }, "CreateChildTicket",
            TicketFlowTests.Brief(a["Dev"].Id, "вторая"), "w1-ticket");
        Assert.True(again.Ok, again.ResultJson);
        Assert.Equal(2, _bed.Store.Read(s => s.Tickets.ListChildren(root.Id)).Count);
    }

    [Fact]
    public void Report_WithAReportLeftWithoutWork_IsHeldOnce_TheSecondGoesThrough()
    {
        var (team, a) = _bed.BuildTeam("Writer", "Reviewer");
        var root = _bed.StartTask(team);
        var ctx = _bed.ActAs(a["Root"], root);
        _bed.Exec(ctx, "SetPlan", new { text = "Writer пишет, Reviewer проверяет" });
        NextTurn(ctx);
        var held = _bed.Exec(ctx, "SubmitReport", new { result = "готово" });
        Assert.False(held.Ok);
        Assert.Contains("Writer", held.ResultJson);
        Assert.Contains("Reviewer", held.ResultJson);
        Assert.True(_bed.Exec(ctx, "SubmitReport", new { result = "готово" }, "second").Ok, "a deliberate report after the reminder goes through");
    }

    [Fact]
    public void HandedInTicket_CannotBePutOnHoldByItsAssignee()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        var rootCtx = _bed.ActAs(a["Root"], root);
        _bed.Exec(rootCtx, "SetPlan", new { text = "всё поручаю Dev" });
        var child = TestBed.ResultId(_bed.Exec(rootCtx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "задача")));
        var dev = _bed.ActAs(a["Dev"], _bed.Ticket(child));
        Assert.True(_bed.Exec(dev, "SubmitReport", new { result = "готово" }).Ok);
        var hold = _bed.Exec(dev, "SetBlocked", new { reason = "задача завершена, не трогать" });
        Assert.False(hold.Ok);
        Assert.Equal(TicketStatus.Review, _bed.Ticket(child).Status);
    }

    [Fact]
    public void ShortTicketId_Resolves_MissingTicketId_ListsOpenTickets()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        var ctx = _bed.ActAs(a["Root"], root);
        _bed.Exec(ctx, "SetPlan", new { text = "всё поручаю Dev" });
        NextTurn(ctx);
        var child = TestBed.ResultId(_bed.Exec(ctx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "задача")));
        var shortId = child.ToString()[..8];
        Assert.True(_bed.Exec(ctx, "SendChildMessage", new { ticketId = shortId, text = "уточнение" }).Ok);
        var missing = _bed.Exec(ctx, "CancelTicket", new { reason = "не нужно" });
        Assert.False(missing.Ok);
        Assert.Contains(child.ToString(), missing.ResultJson);
    }

    [Fact]
    public void Report_CarriesJournalFacts_SubtasksAndArtifacts()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        var rootCtx = _bed.ActAs(a["Root"], root);
        _bed.Exec(rootCtx, "SetPlan", new { text = "всё поручаю Dev" });
        NextTurn(rootCtx);
        var child = TestBed.ResultId(_bed.Exec(rootCtx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "статья")));
        var devCtx = _bed.ActAs(a["Dev"], _bed.Ticket(child));
        Assert.True(_bed.Exec(devCtx, "ShareArtifact", new { recipient = "manager", name = "article.md", content = new string('x', 30000) }).Ok);
        Assert.True(_bed.Exec(devCtx, "SubmitReport", new { result = "Статья в артефакте article.md" }).Ok);
        var report = _bed.Store.Read(s => s.Messages.ListByTicket(child)).Last(m => m.Kind == MessageKind.Report).Body;
        Assert.Contains("[Справка харнеса по журналу]", report);
        Assert.Contains("article.md", report);
        Assert.Equal("Статья в артефакте article.md", _bed.Ticket(child).ResultText); // the facts go with the message, not into the result

        rootCtx = _bed.ActAs(a["Root"], _bed.Ticket(root.Id));
        var question = _bed.Exec(rootCtx, "SendChildMessage", new { ticketId = child, text = "уточни источники" });
        Assert.False(question.Ok); // the assignee is not running in Review: the manager is pointed to RequestChanges
        Assert.Contains("RequestChanges", question.ResultJson);
        var noCheck = _bed.Exec(rootCtx, "AcceptResult", new { ticketId = child });
        Assert.False(noCheck.Ok); // accepting is a check against the ticket's criteria, point by point
        Assert.Contains("criteriaCheck", noCheck.ResultJson);
        Assert.True(_bed.Exec(rootCtx, "AcceptResult", new { ticketId = child, criteriaCheck = "1. выполнен: статья в артефакте" }, "checked").Ok);
        Assert.Contains("Проверка по критериям", _bed.Store.Read(s => s.Messages.ListByTicket(child)).Last(m => m.Kind == MessageKind.Accepted).Body);
        Assert.True(_bed.Exec(rootCtx, "SubmitReport", new { result = "Готово" }).Ok);
        var rootReport = _bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Last(m => m.Kind == MessageKind.Report).Body;
        Assert.Contains("Подзадача \"статья\" (Dev): Done", rootReport);
    }

    [Fact]
    public void Prompt_TellsThePlaceInTheHierarchy_AndCapabilityCards()
    {
        var (_, a) = _bed.BuildTeam("Lead/Dev");
        var lead = _bed.Store.Read(s => ContextBuilder.Build(s, a["Lead"].Id, AgentSnapshot.From(a["Lead"]), 0, null, _bed.Runtime.Cards)).SystemPrompt;
        Assert.Contains("ТВОЁ МЕСТО В ИЕРАРХИЧЕСКОЙ КОМАНДЕ", lead);
        Assert.Contains("Свои вопросы задаёшь только ему", lead);
        Assert.Contains("на их вопросы отвечаешь ты сам", lead);
        Assert.Contains("Возможности: модель", lead);
        Assert.Contains("не придумывай запретов", lead);
    }

    [Fact]
    public void ManagerActsOnlyOnSubtasksOfTheCurrentTask()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var first = _bed.StartTask(team, "первая");
        var firstCtx = _bed.ActAs(a["Root"], first);
        _bed.Exec(firstCtx, "SetPlan", new { text = "поручаю Dev" });
        NextTurn(firstCtx);
        var oldChild = TestBed.ResultId(_bed.Exec(firstCtx, "CreateChildTicket", TicketFlowTests.Brief(a["Dev"].Id, "старая")));
        TicketFlowTests.Report(_bed, a["Dev"], oldChild, "сделано");

        var second = _bed.StartTask(team, "вторая");
        var secondCtx = _bed.ActAs(a["Root"], second);
        var accept = _bed.Exec(secondCtx, "AcceptResult", new { ticketId = oldChild });
        Assert.False(accept.Ok);
        Assert.Contains("другой твоей задаче", accept.ResultJson);
        Assert.Equal(TicketStatus.Review, _bed.Ticket(oldChild).Status); // untouched from the other task
    }

    [Fact]
    public async Task HugeHistory_IsFoldedInPortions_AndTheTurnGoesOn()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with { Context = u.Context with { ContextLimitTokens = 60000, KeepRecentEntries = 2 } });
        var root = bed.StartTask(team);
        bed.Store.Write(s =>
        {
            for (var i = 0; i < 120; i++)
                s.History.Insert(new AgentHistoryEntry { AgentId = a["Root"].Id, Kind = HistoryKind.Inbound, TicketId = root.Id, Content = $"запись {i} " + new string('ш', 3000), CreatedAt = s.Now });
            return 0;
        });
        await bed.DrainAsync();
        Assert.True(bed.Events(EventTypes.ContextCompacted).Count >= 2, "история складывается несколькими порциями");
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public void TeamFolders_GoToEveryEmployee_IncludingNewOnes_WithPurposeInCardsAndConditions()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var specs = Path.Combine(_bed.Root, "specs");
        var code = Path.Combine(_bed.Root, "code");
        Directory.CreateDirectory(specs);
        Directory.CreateDirectory(code);
        var editor = new Core.Tools.PolicyEditor(_bed.Store, _bed.Runtime.Log, [_bed.Data.Root]);
        editor.SaveTeamFolders(team.Id, [
            new Core.Tools.TeamFolder(specs, "спецификации, только читать", Access.Allow, Access.Deny, Access.Deny),
            new Core.Tools.TeamFolder(code, "код проекта", Access.Allow, Access.Ask, Access.Deny),
        ]);
        foreach (var agent in a.Values)
            Assert.Equal(2, _bed.Store.Read(s => s.Settings.GetPolicy(agent.Id)).Folders.Count);
        var late = _bed.Runtime.Teams.AddAgent(a["Root"].Id, "Late", "dev");
        Assert.Contains(_bed.Store.Read(s => s.Settings.GetPolicy(late.Id)).Folders, f => f.Path == code && f.Write == Access.Ask);

        var card = _bed.Store.Read(s => _bed.Runtime.Cards.Card(s, a["Dev"]));
        Assert.Contains("спецификации, только читать", card);
        var root = _bed.Runtime.Runs.StartTask(team.Id, new NewTicket("Задача", "Описание", "Готово"));
        Assert.Contains("Рабочие папки команды", AssignmentOf(root.Id));
        Assert.Contains("код проекта", AssignmentOf(root.Id));

        editor.SaveTeamFolders(team.Id, [new Core.Tools.TeamFolder(code, "код проекта", Access.Allow, Access.Allow, Access.Deny)]);
        var after = _bed.Store.Read(s => s.Settings.GetPolicy(a["Dev"].Id)).Folders;
        Assert.DoesNotContain(after, f => f.Path == specs); // a removed team folder is taken back
        Assert.Contains(after, f => f.Path == code && f.Write == Access.Allow);

        // The purpose is optional: a folder just picked in the UI is saved at once, before the user describes it.
        editor.SaveTeamFolders(team.Id, [new Core.Tools.TeamFolder(specs, "", Access.Allow, Access.Deny, Access.Deny)]);
        Assert.Contains(_bed.Store.Read(s => s.Settings.GetPolicy(a["Dev"].Id)).Folders, f => f.Path == specs);
        Assert.Contains(specs + " (чтение)", _bed.Store.Read(s => _bed.Runtime.Cards.Card(s, a["Dev"])));
    }

    [Fact]
    public void HistoryAndSummaryOfAnotherTask_StayOutOfTheContext()
    {
        var (team, a) = _bed.BuildTeam();
        var old = _bed.StartTask(team, "старая задача");
        _bed.Store.Write(s =>
        {
            s.History.Insert(new AgentHistoryEntry { AgentId = a["Root"].Id, Kind = HistoryKind.Inbound, TicketId = old.Id, Content = "лимит 20000", CreatedAt = s.Now });
            s.History.InsertSummary(new AgentSummary
            {
                Id = Guid.NewGuid(), AgentId = a["Root"].Id, Version = 1, CoversFromEntryId = 0, CoversToEntryId = 0,
                Content = "сводка старой задачи", IsEstimate = true, CreatedAt = s.Now.AddMinutes(-1),
            });
            return 0;
        });
        var current = _bed.StartTask(team, "текущая задача");
        _bed.Store.Write(s =>
        {
            s.History.Insert(new AgentHistoryEntry { AgentId = a["Root"].Id, Kind = HistoryKind.Inbound, TicketId = current.Id, Content = "новое поручение", CreatedAt = s.Now });
            return 0;
        });
        var ctx = _bed.Store.Read(s => ContextBuilder.Build(s, a["Root"].Id, AgentSnapshot.From(a["Root"]), 0, currentTicketId: current.Id));
        Assert.DoesNotContain(ctx.Messages, m => m.Content.Contains("лимит 20000") || m.Content.Contains("сводка старой задачи"));
        Assert.Contains(ctx.Messages, m => m.Content == "новое поручение");
        var back = _bed.Store.Read(s => ContextBuilder.Build(s, a["Root"].Id, AgentSnapshot.From(a["Root"]), 0, currentTicketId: old.Id));
        Assert.Contains(back.Messages, m => m.Content == "лимит 20000"); // the old task keeps its own history
        Assert.DoesNotContain(back.Messages, m => m.Content == "новое поручение");
        Assert.StartsWith("[Текущий ход: задача «текущая задача»", ctx.Messages[^1].Content); // the last word names the task of this turn
        Assert.StartsWith("[Текущий ход:", ctx.NewMessages[^1].Content);
    }

    [Fact]
    public void ServerReportedContext_WinsOverTheProfileDefault_ButNotOverAnExplicitValue()
    {
        var models = """{"data":[{"id":"code","max_input_tokens":393216},{"id":"small","context_length":8192},{"id":"silent"}]}""";
        var contexts = Harness.Providers.OpenAiApi.OpenAiApiProvider.ParseContexts(models);
        var profile = new ProviderProfile { ProviderId = ProviderIds.Api, Settings = new() { ["baseUrl"] = "http://x/v1", ["model"] = "code" } };
        var settings = Harness.Providers.OpenAiApi.OpenAiApiSettings.From(profile);
        var caps = Harness.Providers.OpenAiApi.OpenAiApiCapabilities.Build(settings, ["code", "small", "silent"], DateTime.UtcNow, null, contexts);
        Assert.Equal(393216, caps.FindModel("code")!.ContextTokens);
        Assert.Equal(8192, caps.FindModel("small")!.ContextTokens);
        Assert.Equal(32000, caps.FindModel("silent")!.ContextTokens); // the server said nothing: the profile default
        var explicitCaps = Harness.Providers.OpenAiApi.OpenAiApiCapabilities.Build(settings, ["code"], DateTime.UtcNow, null, contexts, contextExplicit: true);
        Assert.Equal(32000, explicitCaps.FindModel("code")!.ContextTokens);
    }

    [Fact]
    public void Squeeze_ShortensOnlyHugeOldEntries_StoredHistoryStaysWhole()
    {
        var (team, a) = _bed.BuildTeam();
        var big = new string('ф', 30000);
        _bed.Store.Write(s =>
        {
            foreach (var text in new[] { big, "короткая", big, "последняя" })
                s.History.Insert(new AgentHistoryEntry { AgentId = a["Root"].Id, Kind = HistoryKind.Inbound, Content = text, CreatedAt = s.Now });
            return 0;
        });
        var cfg = AgentSnapshot.From(a["Root"]);
        var normal = _bed.Store.Read(s => ContextBuilder.Build(s, a["Root"].Id, cfg, 0));
        var squeezed = _bed.Store.Read(s => ContextBuilder.Build(s, a["Root"].Id, cfg, 0, squeeze: true));
        Assert.True(squeezed.EstimatedTokens < normal.EstimatedTokens - 8000); // one of the two huge entries is old enough
        Assert.Contains(squeezed.Messages, m => m.Content.Contains("запись сокращена харнесом"));
        Assert.Contains(squeezed.Messages, m => m.Content == big); // the last two entries stay whole
        Assert.All(_bed.Store.Read(s => s.History.List(a["Root"].Id, 0, 100)).Where(e => e.Content.Length > 100), e => Assert.Equal(30000, e.Content.Length));
    }

    [Fact]
    public async Task RepeatedProtocolFailure_RetriesOnceWithAdvice_ThenTheManagerDecides()
    {
        using var bed = new TestBed((_, _) => Task.FromResult(ProviderTurnResult.Fail(FailureKind.ProviderError, "Ответ не является JSON по протоколу")));
        var (team, a) = bed.BuildTeam();
        var root = bed.StartTask(team);
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(40);
        while (DateTime.UtcNow < until && bed.Runs(a["Root"].Id).Count(r => r.Status == RunStatus.Failed) < 2)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
            await Task.Delay(300);
        }
        await Task.Delay(1500);
        bed.Runtime.Scheduler.RunOnce();
        await bed.Runtime.Scheduler.WhenIdleAsync();
        Assert.Equal(2, bed.Runs(a["Root"].Id).Count); // one changed retry, no third blind attempt
        Assert.All(bed.Runs(a["Root"].Id), r => Assert.Equal(RunStatus.Failed, r.Status));
        // Every failure leaves the assignee advice, for the automatic retry and for a retry the manager may ask for.
        var advice = bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Where(m => m.Body.StartsWith("Прошлая попытка сорвалась", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, advice.Count);
        Assert.All(advice, m => Assert.Contains("одним JSON", m.Body));
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(root.Id).Status);
    }
}
