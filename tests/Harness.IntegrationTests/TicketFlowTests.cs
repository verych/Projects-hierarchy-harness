using Harness.Core;
using Harness.Core.Model;

namespace Harness.IntegrationTests;

/// <summary>Stage 04: a request travels four levels down and the report comes back up, without any LLM.</summary>
public sealed class TicketFlowTests
{
    [Fact]
    public void Request_GoesDownFourLevels_AndReportComesBackUp()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("PM/Lead/Dev");
        var root = bed.StartTask(team);
        Assert.Equal(TicketOrigin.User, root.Origin);
        Assert.Null(root.CreatedByAgentId);
        Assert.Equal(team.RootAgentId, root.AssignedToAgentId);

        // Down: every manager delegates to its direct report only.
        var tPm = Delegate(bed, a["Root"], root, a["PM"]);
        var tLead = Delegate(bed, a["PM"], tPm, a["Lead"]);
        var tDev = Delegate(bed, a["Lead"], tLead, a["Dev"]);

        // Up: each level reports to its direct manager, which accepts and reports further.
        Report(bed, a["Dev"], tDev, "код написан");
        Accept(bed, a["Lead"], tLead, tDev);
        Report(bed, a["Lead"], tLead, "бэкенд готов");
        Accept(bed, a["PM"], tPm, tLead);
        Report(bed, a["PM"], tPm, "проект готов");
        Accept(bed, a["Root"], root, tPm);
        Report(bed, a["Root"], root, "итог для пользователя");

        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        bed.Runtime.Runs.AcceptRoot(root.Id, "спасибо");
        Assert.Equal(TicketStatus.Done, bed.Ticket(root.Id).Status);
        Assert.All(new[] { tPm, tLead, tDev }, id => Assert.Equal(TicketStatus.Done, bed.Ticket(id).Status));

        // The report of each level was addressed to exactly its direct manager.
        var devReport = bed.Store.Read(s => s.Messages.ListByTicket(tDev)).Single(m => m.Kind == MessageKind.Report);
        Assert.Equal(a["Lead"].Id, devReport.RecipientAgentId);
        var rootReport = bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Single(m => m.Kind == MessageKind.Report);
        Assert.Equal(PartyKind.User, rootReport.RecipientKind);
    }

    [Fact]
    public void ReportIsRejected_WhileSubTicketIsOpen()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("PM");
        var root = bed.StartTask(team);
        Delegate(bed, a["Root"], root, a["PM"]);
        var ctx = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var outcome = bed.Exec(ctx, "SubmitReport", new { result = "рано" });
        Assert.False(outcome.Ok);
        Assert.Contains("не закрыта", outcome.Error);
    }

    [Fact]
    public void RequestChanges_ReturnsToAssigned_AndNewAttemptGetsComments()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var tDev = Delegate(bed, a["Root"], root, a["Dev"]);
        Report(bed, a["Dev"], tDev, "черновик");
        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        Assert.True(bed.Exec(mgr, "RequestChanges", new { ticketId = tDev, comments = "добавь тесты" }).Ok);
        Assert.Equal(TicketStatus.Assigned, bed.Ticket(tDev).Status);
        var last = bed.Store.Read(s => s.Messages.ListByTicket(tDev)).Last();
        Assert.Equal(MessageKind.ChangesRequested, last.Kind);
    }

    [Fact]
    public void RootResult_CanBeReturnedByUser_AndTerminalRetryCreatesLinkedTicket()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam();
        var root = bed.StartTask(team);
        Report(bed, a["Root"], root, "ответ");
        bed.Runtime.Runs.ReturnRoot(root.Id, "переделай");
        Assert.Equal(TicketStatus.Assigned, bed.Ticket(root.Id).Status);
        Report(bed, a["Root"], root, "ответ 2");
        bed.Runtime.Runs.AcceptRoot(root.Id, "");

        var retryId = bed.Runtime.Runs.Retry(root.Id, acknowledgeUnknownSideEffects: false);
        var retry = bed.Ticket(retryId);
        Assert.Equal(root.Id, retry.RetryOfTicketId);
        Assert.Equal(TicketStatus.Assigned, retry.Status);
        Assert.Equal(TicketStatus.Done, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public void Dependencies_BlockUntilDone_AndFailedDependencyNeedsDecision()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var first = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket", Brief(a["Dev1"].Id, "схема БД")));
        var second = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket",
            new { assigneeAgentId = a["Dev2"].Id, title = "API", description = "по схеме", dependsOnTicketIds = new[] { first } }));
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(second).Status);

        Report(bed, a["Dev1"], first, "схема готова");
        mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        Assert.True(bed.Exec(mgr, "AcceptResult", new { ticketId = first }).Ok);
        Assert.Equal(TicketStatus.Assigned, bed.Ticket(second).Status);
    }

    [Fact]
    public void DependencyCycle_AndCrossParentDependency_AreRejected()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev1", "Dev2/Sub");
        var root = bed.StartTask(team);
        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var t2 = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket", Brief(a["Dev2"].Id, "B")));
        var dev2 = bed.ActAs(a["Dev2"], bed.Ticket(t2));
        var sub = TestBed.ResultId(bed.Exec(dev2, "CreateChildTicket", Brief(a["Sub"].Id, "S")));
        mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var cross = bed.Exec(mgr, "CreateChildTicket",
            new { assigneeAgentId = a["Dev1"].Id, title = "X", description = "d", dependsOnTicketIds = new[] { sub } });
        Assert.False(cross.Ok);
        Assert.Contains("одного постановщика", cross.Error);
    }

    [Fact]
    public async Task FailedOrCancelledDependency_BlocksDependents_AndAsksTheCreator()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev1", "Dev2", "Dev3");
        var root = bed.StartTask(team);
        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var first = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket", Brief(a["Dev1"].Id, "база")));
        var second = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket",
            new { assigneeAgentId = a["Dev2"].Id, title = "API", description = "по базе", dependsOnTicketIds = new[] { first } }));
        var third = TestBed.ResultId(bed.Exec(mgr, "CreateChildTicket",
            new { assigneeAgentId = a["Dev3"].Id, title = "UI", description = "по базе", dependsOnTicketIds = new[] { first } }));
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(second).Status);

        bed.Runtime.Runs.RequestTicketAction(first, TicketActionKind.Fail, "исходная задача провалена", null);
        for (var i = 0; i < 20 && !bed.Ticket(first).IsTerminal; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(TicketStatus.Failed, bed.Ticket(first).Status);
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(second).Status);
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(third).Status);
        Assert.Contains("в статусе Failed", bed.Ticket(second).BlockReason);
        var note = bed.Store.Read(s => s.Messages.ListByTicket(second)).Last();
        Assert.Equal(PartyKind.System, note.SenderKind);
        Assert.Equal(a["Root"].Id, note.RecipientAgentId);

        // The creator can still cancel the blocked dependents explicitly; nothing retries on its own.
        bed.Runtime.Runs.RequestTicketAction(second, TicketActionKind.Cancel, "не нужна без базы", null);
        for (var i = 0; i < 20 && !bed.Ticket(second).IsTerminal; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(TicketStatus.Cancelled, bed.Ticket(second).Status);
    }

    internal static object Brief(Guid assignee, string title) =>
        new { assigneeAgentId = assignee, title, description = "описание " + title, acceptanceCriteria = "готово" };

    internal static Guid Delegate(TestBed bed, Agent manager, Guid managerTicket, Agent report) =>
        Delegate(bed, manager, bed.Ticket(managerTicket), report);

    internal static Guid Delegate(TestBed bed, Agent manager, Ticket managerTicket, Agent report)
    {
        var ctx = bed.ActAs(manager, bed.Ticket(managerTicket.Id));
        return TestBed.ResultId(bed.Exec(ctx, "CreateChildTicket", Brief(report.Id, "задача для " + report.Name)));
    }

    internal static void Report(TestBed bed, Agent agent, Guid ticketId, string text) => Report(bed, agent, bed.Ticket(ticketId), text);

    internal static void Report(TestBed bed, Agent agent, Ticket ticket, string text)
    {
        var ctx = bed.ActAs(agent, bed.Ticket(ticket.Id));
        var outcome = bed.Exec(ctx, "SubmitReport", new { result = text });
        Assert.True(outcome.Ok, outcome.ResultJson);
    }

    internal static void Accept(TestBed bed, Agent manager, Guid managerTicket, Guid childTicket)
    {
        var ctx = bed.ActAs(manager, bed.Ticket(managerTicket));
        Assert.True(bed.Exec(ctx, "AcceptResult", new { ticketId = childTicket }).Ok);
    }

    internal static void Accept(TestBed bed, Agent manager, Ticket managerTicket, Guid childTicket) =>
        Accept(bed, manager, managerTicket.Id, childTicket);
}
