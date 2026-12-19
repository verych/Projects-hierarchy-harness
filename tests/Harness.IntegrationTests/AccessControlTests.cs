using Harness.Core;
using Harness.Core.Model;
using static Harness.IntegrationTests.TicketFlowTests;

namespace Harness.IntegrationTests;

/// <summary>
/// Stage 04 barrier before models: sibling, grandchild, other team, forged author, duplicate command,
/// changed assignment and archiving with an active descendant are all refused by Core.
/// </summary>
public sealed class AccessControlTests
{
    [Fact]
    public void ManagerCannotAssignToGrandchild_OrSibling()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev", "Other");
        var root = bed.StartTask(team);
        var ctx = bed.ActAs(a["Root"], root);
        var grandchild = bed.Exec(ctx, "CreateChildTicket", Brief(a["Dev"].Id, "через голову"));
        Assert.False(grandchild.Ok);
        Assert.Contains("непосредственному", grandchild.Error);

        var tLead = Delegate(bed, a["Root"], root, a["Lead"]);
        var lead = bed.ActAs(a["Lead"], bed.Ticket(tLead));
        var sibling = bed.Exec(lead, "CreateChildTicket", Brief(a["Other"].Id, "коллеге"));
        Assert.False(sibling.Ok);
    }

    [Fact]
    public void ManagerCannotReadGrandchildTicket_ChildCannotReadParentOrSibling()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev", "Other");
        var root = bed.StartTask(team);
        var tLead = Delegate(bed, a["Root"], root, a["Lead"]);
        var tOther = Delegate(bed, a["Root"], root, a["Other"]);
        var tDev = Delegate(bed, a["Lead"], tLead, a["Dev"]);

        var rootCtx = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        Assert.False(bed.Exec(rootCtx, "ReadTicket", new { ticketId = tDev }).Ok);      // grandchild
        Assert.True(bed.Exec(rootCtx, "ReadTicket", new { ticketId = tLead }).Ok);      // own child

        var dev = bed.ActAs(a["Dev"], bed.Ticket(tDev));
        Assert.False(bed.Exec(dev, "ReadTicket", new { ticketId = tLead }).Ok);         // parent ticket by known id
        Assert.False(bed.Exec(dev, "ReadTicket", new { ticketId = root.Id }).Ok);
        var other = bed.ActAs(a["Other"], bed.Ticket(tOther));
        Assert.False(bed.Exec(other, "ReadTicket", new { ticketId = tLead }).Ok);       // sibling branch
        Assert.False(bed.Exec(other, "ReadTicket", new { ticketId = Guid.NewGuid() }).Ok); // guessed id
    }

    [Fact]
    public void OtherTeam_IsInvisible()
    {
        using var bed = new TestBed();
        var (team1, a) = bed.BuildTeam("Dev");
        var (team2, b) = bed.BuildTeam("Dev2");
        var r1 = bed.StartTask(team1);
        var r2 = bed.StartTask(team2);
        var ctx = bed.ActAs(a["Root"], r1);
        Assert.False(bed.Exec(ctx, "ReadTicket", new { ticketId = r2.Id }).Ok);
        Assert.False(bed.Exec(ctx, "CreateChildTicket", Brief(b["Dev2"].Id, "чужой команде")).Ok);
    }

    [Fact]
    public void ForgedSenderInPayload_IsRejected_AuthorComesFromRun()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var tDev = Delegate(bed, a["Root"], root, a["Dev"]);
        var dev = bed.ActAs(a["Dev"], bed.Ticket(tDev));
        var forged = bed.Exec(dev, "SendParentMessage", new { kind = "Question", text = "?", senderAgentId = a["Root"].Id });
        Assert.False(forged.Ok);
        Assert.Contains("senderAgentId", forged.Error);

        Assert.True(bed.Exec(dev, "SendParentMessage", new { kind = "Question", text = "вопрос" }).Ok);
        var msg = bed.Store.Read(s => s.Messages.ListByTicket(tDev)).Last();
        Assert.Equal(a["Dev"].Id, msg.SenderAgentId);
        Assert.Equal(a["Root"].Id, msg.RecipientAgentId);
    }

    [Fact]
    public void DuplicateCommand_CreatesExactlyOneTicket_ChangedPayloadIsRejected()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ctx = bed.ActAs(a["Root"], root);
        var first = bed.Exec(ctx, "CreateChildTicket", Brief(a["Dev"].Id, "одна"), commandId: "cmd-1");
        var replay = bed.Exec(ctx, "CreateChildTicket", Brief(a["Dev"].Id, "одна"), commandId: "cmd-1");
        var changed = bed.Exec(ctx, "CreateChildTicket", Brief(a["Dev"].Id, "другая"), commandId: "cmd-1");

        Assert.True(first.Ok);
        Assert.True(replay.Replayed);
        Assert.Equal(first.ResultJson, replay.ResultJson);
        Assert.False(changed.Ok);
        Assert.Single(bed.Store.Read(s => s.Tickets.ListChildren(root.Id)));
    }

    [Fact]
    public void UnknownOperation_AndCallOutsideActiveRun_AreRefused()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var ctx = bed.ActAs(a["Root"], root);
        Assert.False(bed.Exec(ctx, "ExecuteSql", new { sql = "DROP TABLE Ticket" }).Ok);

        bed.Store.Write(s =>
        {
            var run = s.Runs.Get(ctx.Run.Id)!;
            bed.Runtime.Lifecycle.SetStatus(s, run, RunStatus.Completed);
            return 0;
        });
        var after = bed.Exec(ctx, "CreateChildTicket", Brief(a["Dev"].Id, "после завершения"));
        Assert.False(after.Ok);
        Assert.Contains("Вне активного запуска", after.Error);
    }

    [Fact]
    public void AfterReassignment_OldAssigneeCanNoLongerAct()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var t = Delegate(bed, a["Root"], root, a["Dev1"]);
        var oldRun = bed.ActAs(a["Dev1"], bed.Ticket(t));

        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        Assert.True(bed.Exec(mgr, "ReassignTicket", new { ticketId = t, newAssigneeAgentId = a["Dev2"].Id, reason = "смена" }).Ok);
        bed.Runtime.Scheduler.RunOnce(); // stops the old run (no live process here) and completes the switch
        bed.Runtime.Scheduler.RunOnce();

        var ticket = bed.Ticket(t);
        Assert.Equal(a["Dev2"].Id, ticket.AssignedToAgentId);
        Assert.Equal(2, ticket.AssignmentEpoch);
        var late = bed.Exec(oldRun, "SubmitReport", new { result = "поздний ответ" });
        Assert.False(late.Ok);
        Assert.NotEqual(TicketStatus.Review, bed.Ticket(t).Status);
    }

    [Fact]
    public void ReassignToNonDirectReport_IsRejectedBeforeStoppingAnything()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev", "Dev1");
        var root = bed.StartTask(team);
        var t = Delegate(bed, a["Root"], root, a["Dev1"]);
        var mgr = bed.ActAs(a["Root"], bed.Ticket(root.Id));
        var bad = bed.Exec(mgr, "ReassignTicket", new { ticketId = t, newAssigneeAgentId = a["Dev"].Id, reason = "через голову" });
        Assert.False(bad.Ok);
        Assert.Null(bed.Store.Read(s => s.Tickets.GetAction(t)));
    }

    [Fact]
    public void TopologyChange_IsBlockedByUnfinishedWork_EvenWhenBlockedOrPaused()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Lead/Dev", "Other");
        var root = bed.StartTask(team);
        var tLead = Delegate(bed, a["Root"], root, a["Lead"]);
        Delegate(bed, a["Lead"], tLead, a["Dev"]);
        bed.Store.Write(s => { bed.Runtime.Workflow.Block(s, s.Tickets.Get(tLead)!, "ожидание"); return 0; });
        bed.Runtime.Runs.Pause(PauseScopeKind.Team, team.Id);

        Assert.Equal("Busy", Assert.Throws<HarnessException>(() => bed.Runtime.Teams.MoveAgent(a["Dev"].Id, a["Other"].Id)).Code);
        Assert.Equal("Busy", Assert.Throws<HarnessException>(() => bed.Runtime.Teams.ArchiveAgent(a["Lead"].Id, true)).Code);
        Assert.Equal("Busy", Assert.Throws<HarnessException>(() => bed.Runtime.Teams.ArchiveTeam(team.Id)).Code);
    }
}
