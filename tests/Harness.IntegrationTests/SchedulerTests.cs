using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Providers.Test;

namespace Harness.IntegrationTests;

/// <summary>Stage 06 exit: parallelism, one execution per agent, limit=1 without deadlock, budget, restart, pause, cancel.</summary>
public sealed class SchedulerTests
{
    [Fact]
    public async Task WholeHierarchy_CompletesWithTestProvider()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("PM/Dev1", "PM/Dev2");
        var root = bed.StartTask(team);
        await bed.DrainAsync();

        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        var all = bed.Store.Read(s => s.Tickets.ListByTeam(team.Id));
        Assert.Equal(4, all.Count); // root + PM + Dev1 + Dev2
        Assert.All(all.Where(t => t.Id != root.Id), t => Assert.Equal(TicketStatus.Done, t.Status));
        var toUser = bed.Store.Read(s => s.Messages.ListByTicket(root.Id)).Last(m => m.Kind == MessageKind.Report);
        Assert.Equal(PartyKind.User, toUser.RecipientKind);
    }

    [Fact]
    public async Task GlobalLimitOne_ParentReleasesSlotWhileWaiting_NoDeadlock()
    {
        using var bed = new TestBed(limits: new AppLimits { GlobalConcurrency = 1 });
        var (team, _) = bed.BuildTeam("PM/Lead/Dev");
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public async Task DifferentAgents_RunInParallel_SameAgentNeverTwice()
    {
        var concurrent = 0;
        var maxConcurrent = 0;
        var perAgent = new System.Collections.Concurrent.ConcurrentDictionary<Guid, int>();
        var perAgentMax = 0;
        async Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct)
        {
            var now = Interlocked.Increment(ref concurrent);
            var mine = perAgent.AddOrUpdate(r.AgentId, 1, (_, v) => v + 1);
            lock (perAgent)
            {
                maxConcurrent = Math.Max(maxConcurrent, now);
                perAgentMax = Math.Max(perAgentMax, mine);
            }
            await Task.Delay(150, ct);
            perAgent.AddOrUpdate(r.AgentId, 0, (_, v) => v - 1);
            Interlocked.Decrement(ref concurrent);
            return await DemoBehavior.RespondAsync(r, ct);
        }

        using var bed = new TestBed(Handler, limits: new AppLimits { GlobalConcurrency = 4 });
        bed.Store.Write(s => { s.Settings.UpsertProfile(ProfileWithConcurrency(4)); return 0; });
        var (team, _) = bed.BuildTeam("Dev1", "Dev2", "Dev3");
        bed.StartTask(team, "первая");
        bed.StartTask(team, "вторая"); // the root gets two tickets: they must be serialized per agent
        await bed.DrainAsync();

        Assert.True(maxConcurrent >= 2, $"ожидалась параллельность, было {maxConcurrent}");
        Assert.Equal(1, perAgentMax);
    }

    [Fact]
    public async Task BudgetExhaustion_StopsDelegation()
    {
        using var bed = new TestBed(limits: new AppLimits { DefaultMaxRuns = 3 });
        var (team, a) = bed.BuildTeam("A/B/C/D/E");
        var root = bed.StartTask(team);
        await bed.DrainAsync();

        Assert.Contains(bed.Events(Core.Model.EventTypes.CommandRejected), e => e.Summary.Contains("Исчерпан лимит"));
        var budget = bed.Store.Read(s => s.Tickets.GetBudget(root.Id))!;
        Assert.True(budget.UsedRuns <= budget.MaxRuns);
        // Recursive delegation stopped at the budget: the deepest agents never received work.
        Assert.Empty(bed.Store.Read(s => s.Tickets.ListByAssignee(a["D"].Id)));
        Assert.Empty(bed.Store.Read(s => s.Tickets.ListByAssignee(a["E"].Id)));
    }

    [Fact]
    public async Task Restart_KeepsInbox_AndInterruptsUnfinishedRuns()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        bed.Runtime.Scheduler.RunOnce(); // root starts and hangs: simulated crash below
        await Task.Delay(100);

        // A second runtime over the same database plays the role of the restarted application.
        using var restarted = new Core.HarnessRuntime(bed.Store, [new ScriptedProvider()], Path.Combine(bed.Root, "agents"));
        restarted.Commands.RequirePlan = false; // the scripted root delegates without a plan, as in TestBed
        var report = restarted.Recovery.Recover();
        Assert.Equal(1, report.InterruptedRuns);
        Assert.Equal(TicketStatus.Blocked, bed.Ticket(root.Id).Status);
        Assert.Contains(bed.Runs(a["Root"].Id), r => r.Status == RunStatus.Interrupted);

        restarted.Runs.Retry(root.Id, acknowledgeUnknownSideEffects: false);
        for (var i = 0; i < 60 && bed.Ticket(root.Id).Status != TicketStatus.Review; i++)
        {
            restarted.Scheduler.RunOnce();
            await restarted.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public async Task ManagerWithAStoppedSubTicket_IsNotPutToSleep_ItIsToldToDecide()
    {
        Guid devId = default;
        var rootTurns = 0;
        static ProviderTurnResult Answer(params AgentCommand[] cmds) => new()
        {
            Success = true, OutputJson = JsonSerializer.Serialize(new { commands = cmds }, CommandJson.Options),
        };
        static AgentCommand Cmd(string op, object payload) => new(Guid.NewGuid().ToString("N"), op, JsonSerializer.SerializeToElement(payload));
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken _)
        {
            if (r.AgentId == devId)
                return Task.FromResult(ProviderTurnResult.Fail(FailureKind.ProviderError, "Ответ не является JSON по протоколу"));
            var turn = Interlocked.Increment(ref rootTurns);
            var recent = string.Concat(r.Messages.TakeLast(2).Select(m => m.Content));
            return Task.FromResult(turn switch
            {
                1 => Answer(Cmd("CreateChildTicket", TicketFlowTests.Brief(devId, "часть"))),
                _ when recent.Contains("ждут твоего решения") => Answer(Cmd("CancelTicket", new { reason = "сделаю сам", ticketId = "" })),
                _ when recent.Contains("Сбой исполнителя") => Answer(), // read the failure and said nothing
                _ => Answer(Cmd("SubmitReport", new { result = "готово сам" })),
            });
        }
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam("Dev");
        devId = a["Dev"].Id;
        bed.Configure(a["Dev"], u => u with { Run = u.Run with { MaxRetries = 0 } });
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        var notes = bed.Store.Read(s => s.History.List(a["Root"].Id, 0, 500)).Where(e => e.Content.Contains("ждут твоего решения")).ToList();
        Assert.NotEmpty(notes); // the manager was not put to sleep next to a sub-ticket only it can move
    }

    [Fact]
    public async Task ManagerWithAHandedInSubTicket_IsNotPutToSleep_ItIsToldToDecide()
    {
        Guid devId = default;
        var rootTurns = 0;
        static ProviderTurnResult Answer(params AgentCommand[] cmds) => new()
        {
            Success = true, OutputJson = JsonSerializer.Serialize(new { commands = cmds }, CommandJson.Options),
        };
        static AgentCommand Cmd(string op, object payload) => new(Guid.NewGuid().ToString("N"), op, JsonSerializer.SerializeToElement(payload));
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken _)
        {
            if (r.AgentId == devId)
                return Task.FromResult(Answer(Cmd("SubmitReport", new { result = "сделано" })));
            var turn = Interlocked.Increment(ref rootTurns);
            var lastWord = r.Messages.Count > 0 ? r.Messages[^1].Content + (r.Messages.Count > 1 ? r.Messages[^2].Content : "") : "";
            return Task.FromResult(turn switch
            {
                1 => Answer(Cmd("CreateChildTicket", TicketFlowTests.Brief(devId, "часть"))),
                2 => Answer(), // read the report and said nothing: the sub-ticket waits for this manager
                _ when lastWord.Contains("ждут твоего решения") => Answer(Cmd("AcceptResult", new { comment = "ок" })),
                _ => Answer(Cmd("SubmitReport", new { result = "готово" })),
            });
        }
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam("Dev");
        devId = a["Dev"].Id;
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        Assert.All(bed.Store.Read(s => s.Tickets.ListChildren(root.Id)), c => Assert.Equal(TicketStatus.Done, c.Status));
    }

    [Fact]
    public async Task TurnLimit_StopsAnAgentSpinningOnItsOwn()
    {
        static Task<ProviderTurnResult> Spin(ProviderTurnRequest r, CancellationToken _) => Task.FromResult(new ProviderTurnResult
        {
            Success = true,
            OutputJson = JsonSerializer.Serialize(new { commands = new[] {
                new AgentCommand(Guid.NewGuid().ToString("N"), "ListDirectReports", JsonSerializer.SerializeToElement(new { })) } },
                CommandJson.Options),
        });
        using var bed = new TestBed(Spin);
        var (team, a) = bed.BuildTeam();
        bed.Configure(a["Root"], u => u with { Run = u.Run with { MaxTurns = 3, MaxRetries = 0 } });
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        var failure = Assert.Single(bed.Store.Read(s => s.Runs.ListFailures(a["Root"].Id, null, 5)));
        Assert.Contains("подряд без новых сообщений", failure.Evidence);
    }

    [Fact]
    public async Task Restart_KeepsRunWaitingForMessages_AndTheAnswerWakesIt()
    {
        var turns = 0;
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken _)
        {
            var cmd = Interlocked.Increment(ref turns) == 1
                ? new AgentCommand("ask", "SendParentMessage", JsonSerializer.SerializeToElement(new { kind = "Question", text = "Какой объём?" }))
                : new AgentCommand("done", "SubmitReport", JsonSerializer.SerializeToElement(new { result = "готово" }));
            return Task.FromResult(new ProviderTurnResult
            {
                Success = true, OutputJson = JsonSerializer.Serialize(new { commands = new[] { cmd } }, Core.Commands.CommandJson.Options),
            });
        }
        using var bed = new TestBed(Handler);
        var (team, a) = bed.BuildTeam();
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        Assert.Contains(bed.Runs(a["Root"].Id), r => r.Status == RunStatus.Waiting);

        // Nothing runs while the root waits for the user, so a restart has nothing to interrupt.
        using var restarted = new Core.HarnessRuntime(bed.Store, [new ScriptedProvider(Handler)], Path.Combine(bed.Root, "agents"));
        var report = restarted.Recovery.Recover();
        Assert.Equal(0, report.InterruptedRuns);
        Assert.Equal(TicketStatus.InProgress, bed.Ticket(root.Id).Status);

        restarted.Runs.ReplyToRoot(root.Id, "Две страницы");
        for (var i = 0; i < 60 && bed.Ticket(root.Id).Status != TicketStatus.Review; i++)
        {
            restarted.Scheduler.RunOnce();
            await restarted.Scheduler.WhenIdleAsync();
        }
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        Assert.Single(bed.Runs(a["Root"].Id));
    }

    [Fact]
    public async Task Pause_ConfirmsStop_ResumeCreatesNewRun()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam();
        bed.StartTask(team);
        bed.Runtime.Scheduler.RunOnce();
        await WaitFor(() => bed.Runs(a["Root"].Id).Any(r => r.Status == RunStatus.Running));

        bed.Runtime.Runs.Pause(PauseScopeKind.Team, team.Id);
        // Pause confirmation travels through the running executor; under parallel test load it can
        // land a few sweeps later, so wait for the confirmed state instead of asserting immediately.
        for (var i = 0; i < 50 && !bed.Runs(a["Root"].Id).Any(r => r.Status == RunStatus.Paused); i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await bed.Runtime.Scheduler.WhenIdleAsync();
        }
        var paused = Assert.Single(bed.Runs(a["Root"].Id));
        Assert.Equal(RunStatus.Paused, paused.Status);

        bed.Runtime.Runs.Resume(PauseScopeKind.Team, team.Id);
        // Resume is synchronous when the run is already confirmed paused; under load the confirmation
        // may land a tick later, so wait briefly instead of asserting on a racing state.
        IReadOnlyList<AgentRun> runs = [];
        for (var i = 0; i < 100; i++)
        {
            runs = bed.Runs(a["Root"].Id);
            if (runs.Any(r => r.PreviousRunId == paused.Id && r.Status == RunStatus.Queued)) break;
            await Task.Delay(10);
            bed.Runtime.Scheduler.RunOnce();
        }
        Assert.Contains(runs, r => r.Id == paused.Id && r.Status == RunStatus.Cancelled && r.Error == "SupersededByResume");
        Assert.Contains(runs, r => r.PreviousRunId == paused.Id && r.Status == RunStatus.Queued);
    }

    [Fact]
    public async Task UserCancel_StopsWholeSubtree()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam("Dev");
        var root = bed.StartTask(team);
        var tDev = TicketFlowTests.Delegate(bed, a["Root"], root, a["Dev"]);
        bed.Runtime.Scheduler.RunOnce();
        await WaitFor(() => bed.Runs(a["Dev"].Id).Any(r => r.Status == RunStatus.Running));

        bed.Runtime.Runs.RequestTicketAction(root.Id, TicketActionKind.Cancel, "передумал", null);
        // Passes keep going like the real loop: waiting for idle here would wait for the hanging turn itself
        // (until the silence watchdog) before the pass that delivers the cancel to it.
        for (var i = 0; i < 100 && !bed.Ticket(root.Id).IsTerminal; i++)
        {
            bed.Runtime.Scheduler.RunOnce();
            await Task.Delay(50);
        }
        await bed.Runtime.Scheduler.WhenIdleAsync();
        Assert.Equal(TicketStatus.Cancelled, bed.Ticket(root.Id).Status);
        Assert.Equal(TicketStatus.Cancelled, bed.Ticket(tDev).Status);
        Assert.All(bed.Store.Read(s => s.Runs.ListNonTerminal()), r => Assert.Fail("остался активный запуск " + r.Status));
    }

    [Fact]
    public async Task WorkerFailure_NotifiesManager_WhoReassigns()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev1", "Dev2");
        bed.Configure(a["Dev1"], u => u with { Instructions = "[test:fail=RateLimited]", Run = u.Run with { MaxRetries = 0 } });
        var root = bed.StartTask(team);
        await bed.DrainAsync();

        var failure = Assert.Single(bed.Store.Read(s => s.Runs.ListFailures(a["Dev1"].Id, null, 10)));
        Assert.Equal(FailureKind.RateLimited, failure.Kind);
        Assert.Null(failure.RetryAfter); // the provider did not say: never guessed
        Assert.NotEmpty(bed.Events(Core.Model.EventTypes.TicketReassigned));
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
        var reassigned = bed.Store.Read(s => s.Tickets.ListChildren(root.Id)).Single(t => t.AssignmentEpoch == 2);
        Assert.Equal(a["Dev2"].Id, reassigned.AssignedToAgentId);
    }

    [Fact]
    public async Task AuthRequired_IsNeverRetriedByTimer()
    {
        using var bed = new TestBed();
        var (team, a) = bed.BuildTeam("Dev");
        bed.Configure(a["Dev"], u => u with { Instructions = "[test:fail=AuthRequired]", Run = u.Run with { MaxRetries = 5 } });
        bed.StartTask(team);
        await bed.DrainAsync();
        Assert.DoesNotContain(bed.Runs(a["Dev"].Id), r => r.Status == RunStatus.RetryPending);
        Assert.Single(bed.Runs(a["Dev"].Id));
    }

    [Fact]
    public async Task TransientFailure_IsRetriedWithBoundedAttempts()
    {
        var calls = 0;
        var devId = Guid.Empty;
        Task<ProviderTurnResult> Handler(ProviderTurnRequest r, CancellationToken ct) =>
            r.AgentId == devId && Interlocked.Increment(ref calls) <= 1
                ? Task.FromResult(ProviderTurnResult.Fail(FailureKind.NetworkUnavailable, "connect ECONNRESET"))
                : DemoBehavior.RespondAsync(r, ct);
        using var bed = new TestBed(Handler, limits: new AppLimits { MaxRetryBackoffSeconds = 1 });
        var (team, a) = bed.BuildTeam("Dev");
        devId = a["Dev"].Id;
        var root = bed.StartTask(team);
        await bed.DrainAsync();
        await Task.Delay(1500);
        await bed.DrainAsync();

        var runs = bed.Runs(a["Dev"].Id);
        Assert.Contains(runs, r => r.Status == RunStatus.Failed);
        Assert.Contains(runs, r => r.PreviousRunId is not null);
        Assert.Equal(TicketStatus.Review, bed.Ticket(root.Id).Status);
    }

    [Fact]
    public async Task DisabledAgent_HasItsWorkStopped()
    {
        using var bed = new TestBed(TestBed.Hang);
        var (team, a) = bed.BuildTeam();
        bed.StartTask(team);
        bed.Runtime.Scheduler.RunOnce();
        await WaitFor(() => bed.Runs(a["Root"].Id).Any(r => r.Status == RunStatus.Running));
        bed.Configure(a["Root"], u => u with { IsEnabled = false });
        bed.Runtime.Scheduler.RunOnce();
        await bed.Runtime.Scheduler.WhenIdleAsync();
        Assert.All(bed.Runs(a["Root"].Id), r => Assert.Equal(RunStatus.Cancelled, r.Status));
    }

    internal static async Task WaitFor(Func<bool> condition, int timeoutMs = 5000)
    {
        for (var waited = 0; waited < timeoutMs && !condition(); waited += 20)
            await Task.Delay(20);
        Assert.True(condition(), "условие не наступило");
    }

    private static ProviderProfile ProfileWithConcurrency(int n) => new()
    {
        Id = ProviderRegistry.TestProfile.Id, ProviderId = ProviderIds.Test, Name = "test", IsConfirmed = true, MaxConcurrency = n,
    };
}
