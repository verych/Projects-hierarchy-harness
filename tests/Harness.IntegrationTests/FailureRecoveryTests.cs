using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Test;

namespace Harness.IntegrationTests;

/// <summary>Stage 13 scenarios: failures at every level, repeated reassignment, unconfirmed stops and crash injection.</summary>
public sealed class FailureRecoveryTests
{
    [Fact]
    public async Task MiddleManagerFailure_NotifiesManager_WhoReassigns()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("PM/Dev1", "PM/Dev2");
        bed.Configure(a["Dev1"], u => u with { Instructions = "[test:fail=RateLimited]", Run = u.Run with { MaxRetries = 0 } });
        var root = bed.StartTask(team);
        await bed.DrainAsync();

        var failure = Assert.Single(bed.Store.Read(s => s.Runs.ListFailures(a["Dev1"].Id, null, 10)));
        Assert.Equal(FailureKind.RateLimited, failure.Kind);
        var pmTicket = Assert.Single(bed.Store.Read(s => s.Tickets.ListChildren(root.Id)));
        var devTicket = Assert.Single(bed.Store.Read(s => s.Tickets.ListChildren(pmTicket.Id)), t => t.AssignmentEpoch == 2);
        Assert.Equal(a["Dev2"].Id, devTicket.AssignedToAgentId);
        var toPm = bed.Store.Read(s => s.Messages.ListByTicket(devTicket.Id))
            .Single(m => m.Kind == MessageKind.Failure && m.RecipientAgentId == a["PM"].Id);
        Assert.Equal(PartyKind.System, toPm.SenderKind);
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public async Task RootFailure_RecordsFailure_AndNotifiesUser()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with { Instructions = "[test:fail=ProcessCrashed]", Run = u.Run with { MaxRetries = 0 } });
        var root = bed.StartTask(team);
        await bed.DrainAsync();

        var failure = Assert.Single(bed.Store.Read(s => s.Runs.ListFailures(a["Root"].Id, null, 10)));
        Assert.Equal(FailureKind.ProcessCrashed, failure.Kind);
        Assert.NotEmpty(failure.Evidence);
        var toUser = bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Last(m => m.Kind == MessageKind.Failure);
        Assert.Equal(PartyKind.User, toUser.RecipientKind);
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public async Task DoubleReassignment_IncrementsEpoch_AndKeepsEveryAssignment()
    {
        var first = Guid.Empty;
        var second = Guid.Empty;
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct) =>
            r.AgentId == first || r.AgentId == second ? TestBed.Hang(r, ct) : DemoBehavior.RespondAsync(r, ct);
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam("Dev1", "Dev2", "Dev3");
        first = a["Dev1"].Id;
        second = a["Dev2"].Id;
        var root = bed.StartTask(team);
        var ticket = Delegate(bed, a["Root"], root, a["Dev1"]);
        bed.Runtime.Scheduler.RunOnce();
        await SchedulerTests.WaitFor(() => bed.Runs(a["Dev1"].Id).Any(r => r.Status == RunStatus.Running));

        bed.Runtime.Runs.RequestTicketAction(ticket, TicketActionKind.Reassign, "первый перенос", a["Dev2"].Id);
        for (var i = 0; i < 40; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            if (bed.Runs(a["Dev2"].Id).Any(r => r.Status == RunStatus.Running)) break;
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        Assert.Contains(bed.Runs(a["Dev2"].Id), r => r.Status == RunStatus.Running);
        bed.Runtime.Runs.RequestTicketAction(ticket, TicketActionKind.Reassign, "второй перенос", a["Dev3"].Id);
        for (var i = 0; i < 40 && bed.Ticket(ticket).AssignmentEpoch != 3; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }

        var child = Assert.Single(bed.Store.Read(s => s.Tickets.ListChildren(root.Id)));
        Assert.Equal(3, child.AssignmentEpoch);
        var assignments = bed.Store.Read(s => s.Tickets.ListAssignments(child.Id)).OrderBy(x => x.AssignmentEpoch).ToList();
        Assert.Equal(a["Dev2"].Id, assignments.Single(x => x.AssignmentEpoch == 2).NewAgentId);
        Assert.Equal(a["Dev3"].Id, assignments.Single(x => x.AssignmentEpoch == 3).NewAgentId);
        Assert.All(bed.Runs(a["Dev1"].Id).Concat(bed.Runs(a["Dev2"].Id)), r => Assert.True(r.IsTerminal));
    }

    [Fact]
    public async Task UnconfirmedStop_KeepsReassignmentPending_UntilUserConfirms()
    {
        var dev1 = Guid.Empty;
        var providerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct)
        {
            if (r.AgentId != dev1) return DemoBehavior.RespondAsync(r, ct);
            providerEntered.TrySetResult();
            return UnconfirmableStop(r, ct);
        }
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam("Dev1", "Dev2");
        dev1 = a["Dev1"].Id;
        var root = bed.StartTask(team);
        var ticket = Delegate(bed, a["Root"], root, a["Dev1"]);
        bed.Runtime.Scheduler.RunOnce();
        await SchedulerTests.WaitFor(() => bed.Runs(a["Dev1"].Id).Any(r => r.Status == RunStatus.Running));

        // Running means the scheduler claimed the run, not that an external process has started.
        await providerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        bed.Runtime.Runs.RequestTicketAction(ticket, TicketActionKind.Reassign, "перенос", a["Dev2"].Id);
        Assert.Contains("ReassignmentPending", bed.Ticket(ticket).BlockReason);
        // Phase 2 cancels the running assignment; the unconfirmable stop keeps it PotentiallyActive.
        for (var i = 0; i < 50 && !bed.Runs(a["Dev1"].Id).Any(r => r.PotentiallyActive); i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        var stuck = Assert.Single(bed.Runs(a["Dev1"].Id), r => r.PotentiallyActive);
        Assert.Equal(1, bed.Ticket(ticket).AssignmentEpoch);

        bed.Runtime.Runs.ConfirmStopped(stuck.Id);
        for (var i = 0; i < 20 && bed.Ticket(ticket).AssignmentEpoch != 2; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(2, bed.Ticket(ticket).AssignmentEpoch);
        Assert.Equal(a["Dev2"].Id, bed.Ticket(ticket).AssignedToAgentId);
    }

    [Fact]
    public async Task CrashDuringReassignment_LeavesNoDuplicateRuns_AndResumesPendingAction()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam("Dev1", "Dev2");
        var root = bed.StartTask(team);
        var ticket = Delegate(bed, a["Root"], root, a["Dev1"]);
        bed.Runtime.Scheduler.RunOnce();
        await SchedulerTests.WaitFor(() => bed.Runs(a["Dev1"].Id).Any(r => r.Status == RunStatus.Running));
        bed.Runtime.Runs.RequestTicketAction(ticket, TicketActionKind.Reassign, "перенос", a["Dev2"].Id);
        Assert.Contains("ReassignmentPending", bed.Ticket(ticket).BlockReason);

        // The restarted application resumes the stored action without creating a second writer.
        using var restarted = new Core.HarnessRuntime(bed.Store, [new ScriptedProvider()], Path.Combine(bed.Root, "agents"));
        restarted.Recovery.Recover();
        for (var i = 0; i < 40 && bed.Ticket(ticket).AssignmentEpoch != 2; i++)
        {
            restarted.Scheduler.RunOnce();
            await restarted.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(2, bed.Ticket(ticket).AssignmentEpoch);
        Assert.Equal(a["Dev2"].Id, bed.Ticket(ticket).AssignedToAgentId);
        var dev1Runs = bed.Runs(a["Dev1"].Id);
        Assert.All(dev1Runs, r => Assert.True(r.IsTerminal));
        Assert.Single(bed.Runs(a["Dev2"].Id));
    }

    [Fact]
    public void CrashBeforeSideEffect_LeavesStartedTool_AndRequiresAcknowledgedRetry()
    {
        var bed = new TestBed(withTools: true);
        try
        {
            var (team, a) = bed.BuildTeam("Dev");
            var root = bed.StartTask(team);
            var ticket = Delegate(bed, a["Root"], root, a["Dev"]);
            bed.Store.Write(s =>
            {
                s.Settings.UpsertPolicy(new LegacyPolicy
                {
                    AgentId = a["Dev"].Id,
                    Directories = [new DirectoryGrant(Path.Combine(bed.Root, "w"), true, true, false)],
                    AllowedTools = ["WriteFile"], Version = 1,
                });
                return 0;
            });
            Directory.CreateDirectory(Path.Combine(bed.Root, "w"));
            var ctx = bed.ActAs(a["Dev"], bed.Ticket(ticket));
            bed.Gateway!.BeforeSideEffect = _ => throw new InvalidOperationException("сбой приложения до записи файла");
            var request = bed.Exec(ctx, "WriteFile", new { path = "f.txt", content = "x" });
            Assert.True(request.AwaitingApproval, request.ResultJson);
            bed.Runtime.Approvals.Decide(Assert.Single(bed.Runtime.Approvals.Pending()).Id, true);

            Assert.Throws<InvalidOperationException>(() => bed.CompleteApproved(ctx));
            var invocation = Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(a["Dev"].Id, ctx.Run.Id, 10)));
            Assert.Equal(ToolInvocationState.OutcomeUnknown, invocation.State);
            Assert.False(File.Exists(Path.Combine(bed.Root, "w", "f.txt")));

            using var restarted = new Core.HarnessRuntime(bed.Store, [new ScriptedProvider()], Path.Combine(bed.Root, "agents"));
            restarted.Recovery.Recover();
            var after = Assert.Single(bed.Store.Read(s => s.Tools.ListInvocations(a["Dev"].Id, ctx.Run.Id, 10)));
            Assert.Equal(ToolInvocationState.OutcomeUnknown, after.State);
            Assert.Throws<HarnessException>(() => restarted.Runs.Retry(ticket, acknowledgeUnknownSideEffects: false));
            restarted.Runs.Retry(ticket, acknowledgeUnknownSideEffects: true);
        }
        finally
        {
            bed.Dispose();
        }
    }

    private static async Task<ProviderTurnResult> UnconfirmableStop(ProviderTurnRequest r, CancellationToken ct)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        catch (OperationCanceledException)
        {
            // The adapter cannot prove the child process tree is dead.
        }
        return new ProviderTurnResult
        {
            Success = false, StopConfirmed = false,
            Failure = new ProviderFailure(FailureKind.UnknownFailure, "остановка не подтверждена"),
        };
    }

    private static Guid Delegate(TestBed bed, Agent parent, Ticket parentTicket, Agent child) =>
        TicketFlowTests.Delegate(bed, parent, parentTicket, child);
}
