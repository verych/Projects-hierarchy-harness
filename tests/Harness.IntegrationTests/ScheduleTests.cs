using System.Text.Json;
using Harness.Core;
using Harness.Core.Commands;
using Harness.Core.Model;
using Harness.Core.Schedules;

namespace Harness.IntegrationTests;

/// <summary>Plan 25: scenarios 1-12 of spec 11 D14 on the real SQLite store with explicit clock values.</summary>
public sealed class ScheduleTests : IDisposable
{
    private readonly TestBed _bed = new();
    private static readonly DateTime Day = new(2026, 11, 2, 0, 0, 0, DateTimeKind.Utc);

    public void Dispose() => _bed.Dispose();

    private ScheduleService S => _bed.Runtime.Schedules;

    [Fact]
    public void DailyCron_CreatesOneRootTicketPerSlot_NoDuplicateOnRepeatedTicks()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var x = S.Create(Daily(a["Root"].Id, "0 7 * * *"), null, true, Day.AddHours(6));
        S.Tick(Day.AddHours(7).AddSeconds(20));
        S.Tick(Day.AddHours(7).AddSeconds(40));
        var roots = _bed.Store.Read(s => s.Tickets.ListByTeam(team.Id)).Where(t => t.Title.StartsWith("[Расписание]")).ToList();
        var ticket = Assert.Single(roots);
        Assert.Equal(a["Root"].Id, ticket.AssignedToAgentId);
        Assert.Empty(_bed.Store.Read(s => s.Tickets.ListByAssignee(a["Dev"].Id))); // others only through the root's own tickets
        Assert.Equal(Day.AddDays(1).AddHours(7), _bed.Store.Read(s => s.Schedules.Get(x.Id))!.NextDueUtc);
    }

    [Fact]
    public async Task ThreeMinuteWatch_AlignedSlots_NoParallelProbe_NotifiesManagerOnce()
    {
        var (_, a, ticket) = Worker();
        var gate = new SemaphoreSlim(0);
        var calls = 0;
        var states = new Queue<ResourceState>([ResourceState.Unavailable, ResourceState.Available, ResourceState.Available]);
        S.Probe = async (_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            await gate.WaitAsync();
            return new ProbeResult(states.Dequeue(), "test");
        };
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: true, initial: false), null, true, Day);
        Assert.Equal(Day.AddMinutes(3), x.NextDueUtc);
        S.Tick(Day.AddMinutes(3).AddSeconds(5));
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref calls) >= 1, TimeSpan.FromSeconds(10))); // probes start on the thread pool
        S.Tick(Day.AddMinutes(6).AddSeconds(5)); // the first probe still hangs: the next slot is skipped, not run in parallel
        await Task.Delay(300);
        Assert.Equal(1, calls);
        gate.Release(3);
        await S.WhenProbesIdleAsync();
        S.Tick(Day.AddMinutes(9).AddSeconds(5));
        await S.WhenProbesIdleAsync();
        Assert.Equal(2, calls);
        var messages = _bed.Store.Read(s => s.Messages.ListByTicket(ticket)).Where(m => m.Body.Contains("Системная проверка ресурса")).ToList();
        var note = Assert.Single(messages);
        Assert.Equal(a["Root"].Id, note.RecipientAgentId); // the direct manager, nobody else
        Assert.Equal(PartyKind.System, note.SenderKind);
        Assert.Equal(ScheduleState.Completed, _bed.Store.Read(s => s.Schedules.Get(x.Id))!.State); // StopOnSuccess
        Assert.Equal(0, _bed.Provider.Calls); // no LLM on a poll (D14 item 12)
    }

    [Fact]
    public async Task AlwaysAvailable_InitialNotificationFollowsTheSetting()
    {
        var (_, a, ticket) = Worker();
        S.Probe = (_, _, _) => Task.FromResult(new ProbeResult(ResourceState.Available, "ok"));
        S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: false, initial: false), null, true, Day);
        S.Tick(Day.AddMinutes(3).AddSeconds(1));
        await S.WhenProbesIdleAsync();
        Assert.DoesNotContain(_bed.Store.Read(s => s.Messages.ListByTicket(ticket)), m => m.Body.Contains("Системная проверка"));
        S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: false, initial: true) with { Name = "с первым" }, null, true, Day);
        S.Tick(Day.AddMinutes(6).AddSeconds(1));
        await S.WhenProbesIdleAsync();
        Assert.Single(_bed.Store.Read(s => s.Messages.ListByTicket(ticket)), m => m.Body.Contains("Системная проверка"));
    }

    [Fact]
    public void HourOffline_SkipDoesNotCatchUp_MorningRunsOnceWithinGrace_NotAtNight()
    {
        var (_, a, ticket) = Worker();
        var watch = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: false, initial: false), null, true, Day);
        S.Probe = (_, _, _) => Task.FromResult(new ProbeResult(ResourceState.Unavailable, "down"));
        S.Tick(Day.AddHours(1)); // an hour later: 20 missed slots, Skip queues at most the on-time one
        Assert.True(_bed.Store.Read(s => s.Schedules.ListRuns(watch.Id, 100)).Count <= 1);

        var morning = S.Create(Daily(a["Root"].Id, "0 7 * * *") with { MissedRunPolicy = MissedRunPolicy.RunLatestWithinGrace, MaxLatenessSeconds = 4 * 3600 },
            null, true, Day.AddHours(6));
        S.Tick(Day.AddHours(8).AddMinutes(15)); // 08:15: still relevant, runs once
        Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(morning.Id, 10)));
        S.Tick(Day.AddDays(1).AddHours(23)); // next day 23:00: the window has passed
        Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(morning.Id, 10)));
    }

    [Fact]
    public void CrashAfterReserve_IsDeliveredOnceAfterRestart()
    {
        var (team, a) = _bed.BuildTeam();
        var x = S.Create(Daily(a["Root"].Id, "0 7 * * *"), null, true, Day.AddHours(6));
        // Reserve only (as if the process died before delivery): a fresh service delivers it once.
        _bed.Store.Write(s =>
        {
            var schedule = s.Schedules.Get(x.Id)!;
            s.Schedules.TryInsertRun(new ScheduleRun { Id = Guid.NewGuid(), ScheduleId = x.Id, ScheduledForUtc = Day.AddHours(7), CreatedAtUtc = Day.AddHours(7), Status = ScheduleRunStatus.Queued });
            var v = schedule.Version;
            schedule.NextDueUtc = Day.AddDays(1).AddHours(7);
            schedule.Version++;
            s.Schedules.Update(schedule, v);
            return 0;
        });
        Assert.False(_bed.Store.Write(s => s.Schedules.TryInsertRun(new ScheduleRun
        {
            Id = Guid.NewGuid(), ScheduleId = x.Id, ScheduledForUtc = Day.AddHours(7), CreatedAtUtc = Day, Status = ScheduleRunStatus.Queued,
        }))); // the unique occurrence key refuses the same slot
        using var restarted = new HarnessRuntime(_bed.Store, [new Harness.Providers.Test.ScriptedProvider()], Path.Combine(_bed.Root, "agents"));
        restarted.Schedules.Tick(Day.AddHours(7).AddMinutes(1));
        restarted.Schedules.Tick(Day.AddHours(7).AddMinutes(2));
        Assert.Single(_bed.Store.Read(s => s.Tickets.ListByTeam(team.Id)), t => t.Title.StartsWith("[Расписание]"));
    }

    [Fact]
    public void BusyRoot_QueueOneKeepsOneWaiting_ThirdIsSkipped()
    {
        var (_, a) = _bed.BuildTeam();
        var x = S.Create(Daily(a["Root"].Id, "0 * * * *") with { OverlapPolicy = OverlapPolicy.QueueOne }, null, true, Day);
        S.Tick(Day.AddHours(1).AddSeconds(5));
        S.Tick(Day.AddHours(2).AddSeconds(5));
        S.Tick(Day.AddHours(3).AddSeconds(5));
        var runs = _bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10));
        Assert.Single(runs, r => r.Status == ScheduleRunStatus.Running);
        Assert.Single(runs, r => r.Status == ScheduleRunStatus.Queued);
        Assert.Single(runs, r => r.Status == ScheduleRunStatus.Skipped);
    }

    [Fact]
    public void DstAndStoredZone_NoDuplicatesNoDrift()
    {
        var berlin = new Schedule { CronExpression = "30 2 * * *", TimeZoneId = "Europe/Berlin" };
        var spring = ScheduleCalendar.Preview(berlin, new DateTime(2026, 3, 27, 0, 0, 0, DateTimeKind.Utc), 5);
        var autumn = ScheduleCalendar.Preview(berlin, new DateTime(2026, 10, 23, 0, 0, 0, DateTimeKind.Utc), 5);
        Assert.Equal(spring.Count, spring.Distinct().Count());
        Assert.Equal(5, autumn.Select(t => TimeZoneInfo.ConvertTimeFromUtc(t, ScheduleCalendar.Zone("Europe/Berlin")).Date).Distinct().Count());
        var tokyo = new Schedule { CronExpression = "0 7 * * *", TimeZoneId = "Asia/Tokyo" };
        Assert.Equal(22, ScheduleCalendar.Next(tokyo, Day)!.Value.Hour); // 07:00 Tokyo regardless of the PC's zone
        var every = new Schedule { IntervalSeconds = 180, AnchorUtc = Day };
        Assert.Equal(Day.AddMinutes(30), ScheduleCalendar.Next(every, Day.AddMinutes(27).AddSeconds(59))); // fixed rate from the anchor
    }

    [Fact]
    public async Task ExpiredOrClosedTicket_StopsChecks()
    {
        var (_, a, ticket) = Worker();
        var calls = 0;
        S.Probe = (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult(new ProbeResult(ResourceState.Unavailable, "down")); };
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: true, initial: false) with { ExpiresAtUtc = Day.AddMinutes(5) }, null, true, Day);
        S.Tick(Day.AddMinutes(3).AddSeconds(1));
        await S.WhenProbesIdleAsync();
        S.Tick(Day.AddMinutes(6).AddSeconds(1));
        await S.WhenProbesIdleAsync();
        Assert.Equal(1, calls);
        Assert.Equal(ScheduleState.Expired, _bed.Store.Read(s => s.Schedules.Get(x.Id))!.State);
    }

    [Fact]
    public void Agent_CannotScheduleForeignAgent_OrDisallowedUrl()
    {
        var (team, a) = _bed.BuildTeam("Dev", "Other");
        var root = _bed.StartTask(team);
        var dev = _bed.ActAs(a["Dev"], _bed.Ticket(Delegate(a["Root"], root, a["Dev"])));
        var foreign = _bed.Exec(dev, "RequestSchedule", new { kind = "IntervalTask", name = "x", targetAgentId = a["Other"].Id, ticketId = root.Id,
            instruction = "do", intervalSeconds = 600, ttlMinutes = 60 });
        Assert.False(foreign.Ok);
        var url = _bed.Exec(dev, "RequestSchedule", new { kind = "ResourceWatch", name = "probe", url = "http://10.0.0.1/admin", intervalSeconds = 180, ttlMinutes = 60 });
        Assert.False(url.Ok);
        Assert.Contains("разрешённые", url.ResultJson);
        Assert.Contains(_bed.Events(EventTypes.CommandRejected), e => e.Summary.Contains("RequestSchedule"));
        _bed.Store.Write(s => { s.Settings.Set(ScheduleService.AllowedHostsKey, "status.example.org"); return 0; });
        var ok = _bed.Exec(dev, "RequestSchedule", new { kind = "ResourceWatch", name = "probe", url = "https://status.example.org/health", intervalSeconds = 180, ttlMinutes = 60 });
        Assert.True(ok.Ok, ok.ResultJson);
        Assert.Single(JsonDocument.Parse(_bed.Exec(dev, "ListOwnSchedules", new { }).ResultJson).RootElement.EnumerateArray());
    }

    [Theory]
    [InlineData(ScheduleState.Paused)]
    [InlineData(ScheduleState.Cancelled)]
    public void QueuedTask_AfterPauseOrCancel_NeverCreatesTicket(ScheduleState state)
    {
        var (team, a) = _bed.BuildTeam();
        var x = S.Create(Daily(a["Root"].Id, "0 7 * * *"), null, true, Day);
        S.RunNow(x.Id, Day.AddHours(1));
        S.SetState(x.Id, state, null, true, Day.AddHours(1));
        S.Tick(Day.AddHours(1));
        Assert.Empty(_bed.Store.Read(s => s.Tickets.ListByTeam(team.Id)));
        Assert.Equal(ScheduleRunStatus.Skipped, Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10))).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LateProbe_AfterPause_DoesNotNotifyEvenAfterResume(bool resume)
    {
        var (_, a, ticket) = Worker();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        S.Probe = (_, _, _) => { started.SetResult(); return result.Task; };
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: true, initial: true), null, true, Day);
        S.Tick(Day.AddMinutes(3));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        S.SetState(x.Id, ScheduleState.Paused, null, true, Day.AddMinutes(3));
        if (resume) S.SetState(x.Id, ScheduleState.Active, null, true, Day.AddMinutes(3));
        result.SetResult(new ProbeResult(ResourceState.Available, "late success"));
        await S.WhenProbesIdleAsync();
        Assert.DoesNotContain(_bed.Store.Read(s => s.Messages.ListByTicket(ticket)), m => m.Body.Contains("Системная проверка"));
        Assert.Equal(ScheduleRunStatus.Skipped, Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10))).Status);
        Assert.Equal(resume ? ScheduleState.Active : ScheduleState.Paused, _bed.Store.Read(s => s.Schedules.Get(x.Id))!.State);
    }

    [Fact]
    public async Task LateProbe_AfterTicketCloses_DoesNotNotify()
    {
        var (_, a, ticket) = Worker();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<ProbeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        S.Probe = (_, _, _) => { started.SetResult(); return result.Task; };
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: true, initial: true), null, true, Day);
        S.Tick(Day.AddMinutes(3));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _bed.Store.Write(s =>
        {
            var t = s.Tickets.Get(ticket)!;
            var version = t.Version;
            t.Status = TicketStatus.Cancelled;
            t.Version++;
            s.Tickets.Update(t, version);
            return 0;
        });
        result.SetResult(new ProbeResult(ResourceState.Available, "late success"));
        await S.WhenProbesIdleAsync();
        Assert.DoesNotContain(_bed.Store.Read(s => s.Messages.ListByTicket(ticket)), m => m.Body.Contains("Системная проверка"));
        Assert.Equal(ScheduleRunStatus.Skipped, Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10))).Status);
    }

    [Fact]
    public async Task ResourceWatch_UsesOwnersCurrentNetworkProfile()
    {
        var (_, a, ticket) = Worker();
        var routes = new List<Core.Providers.EffectiveNetwork>();
        S.Probe = (_, network, _) =>
        {
            routes.Add(network);
            return Task.FromResult(new ProbeResult(ResourceState.Unavailable, "down"));
        };
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: false, initial: false), null, true, Day);
        _bed.Store.Write(s =>
        {
            Core.Providers.NetworkProfiles.SetForAgent(s, a["Dev"].Id,
                new NetworkSettings { Mode = NetworkMode.CustomHttpProxy, ProxyUrl = "http://127.0.0.1:12345" });
            return 0;
        });
        S.Tick(Day.AddMinutes(3));
        await S.WhenProbesIdleAsync();
        _bed.Store.Write(s => { Core.Providers.NetworkProfiles.SetForAgent(s, a["Dev"].Id, new NetworkSettings { Mode = NetworkMode.Direct }); return 0; });
        S.Tick(Day.AddMinutes(6));
        await S.WhenProbesIdleAsync();
        Assert.Equal(2, routes.Count);
        Assert.Equal("http://127.0.0.1:12345", routes[0].ProxyUrl);
        Assert.Equal(NetworkMode.Direct, routes[1].Mode);
        Assert.Equal(2, _bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10)).Count);
    }

    [Fact]
    public async Task QueuedWatch_AfterHostPermissionRevoked_DoesNotProbe()
    {
        var (_, a, ticket) = Worker();
        _bed.Store.Write(s => { s.Settings.Set(ScheduleService.AllowedHostsKey, "api.example.org"); return 0; });
        var x = S.Create(Watch(a["Dev"].Id, ticket, "*/3 * * * *", stop: false, initial: false)
            with { ExpiresAtUtc = Day.AddHours(1) }, a["Dev"].Id, false, Day);
        var calls = 0;
        S.Probe = (_, _, _) => { calls++; return Task.FromResult(new ProbeResult(ResourceState.Available, "ok")); };
        S.RunNow(x.Id, Day.AddMinutes(1));
        _bed.Store.Write(s => { s.Settings.Set(ScheduleService.AllowedHostsKey, ""); return 0; });
        S.Tick(Day.AddMinutes(1));
        await S.WhenProbesIdleAsync();
        Assert.Equal(0, calls);
        Assert.Equal("AccessDenied", Assert.Single(_bed.Store.Read(s => s.Schedules.ListRuns(x.Id, 10))).ErrorCode);
    }

    [Fact]
    public async Task TcpProbe_DeniedDestination_DoesNotConnect()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            var result = await ResourceProbe.RunAsync(new ProbeDefinition { Type = "tcp", Host = "127.0.0.1", Port = port },
                Core.Providers.EffectiveNetwork.Direct, (_, _) => false, default);
            Assert.Equal(ResourceState.ProbeError, result.State);
            Assert.False(listener.Pending());
        }
        finally { listener.Stop(); }
    }

    /// <summary>
    /// The system clock jumps back an hour after a slot ran, then forward three days: the slot is never repeated
    /// (unique occurrence key), the jump forward gives at most one run under Skip, and the next slot is a real
    /// 07:00 after the new time, so a clock change neither duplicates nor bursts.
    /// </summary>
    [Fact]
    public void SystemClockJumps_BackAndForward_NoDuplicateNoBurst()
    {
        var (team, a) = _bed.BuildTeam();
        var x = S.Create(Daily(a["Root"].Id, "0 7 * * *"), null, true, Day.AddHours(6));
        int Roots() => _bed.Store.Read(s => s.Tickets.ListByTeam(team.Id)).Count(t => t.Title.StartsWith("[Расписание]"));
        S.Tick(Day.AddHours(7).AddSeconds(20));
        Assert.Equal(1, Roots());
        S.Tick(Day.AddHours(6)); // clock set back by an hour
        S.Tick(Day.AddHours(7).AddSeconds(30)); // and the same 07:00 comes again
        Assert.Equal(1, Roots());
        CloseScheduledRoots(team.Id, x.Id);
        S.Tick(Day.AddDays(3).AddHours(8)); // clock jumps three days forward
        Assert.True(Roots() <= 2, "скачок вперёд не должен догонять пропущенные дни");
        var next = _bed.Store.Read(s => s.Schedules.Get(x.Id))!.NextDueUtc!.Value;
        Assert.Equal(Day.AddDays(4).AddHours(7), next);
    }

    /// <summary>Plan 25.7 and 26: a planned CronTask run uses the target's network profile at the time of the run, not at creation.</summary>
    [Fact]
    public async Task ScheduledTaskRun_UsesTargetsCurrentNetworkProfile()
    {
        var routes = new List<Core.Providers.EffectiveNetwork>();
        using var bed = new TestBed((r, _) =>
        {
            lock (routes)
                routes.Add(r.Network);
            return Task.FromResult(new Core.Providers.ProviderTurnResult { Success = true, OutputJson = "{\"commands\":[]}" });
        });
        var (team, a) = bed.BuildTeam();
        bed.Runtime.Schedules.Create(Daily(a["Root"].Id, "0 7 * * *"), null, true, Day.AddHours(6));
        bed.Store.Write(s =>
        {
            Core.Providers.NetworkProfiles.SetForAgent(s, a["Root"].Id,
                new NetworkSettings { Mode = NetworkMode.CustomHttpProxy, ProxyUrl = "http://127.0.0.1:23456" });
            return 0;
        });
        bed.Runtime.Schedules.Tick(Day.AddHours(7).AddSeconds(10));
        Assert.Single(bed.Store.Read(s => s.Tickets.ListByTeam(team.Id)), t => t.Title.StartsWith("[Расписание]"));
        bed.Runtime.Scheduler.RunOnce();
        await bed.Runtime.Scheduler.WhenIdleAsync();
        Assert.NotEmpty(routes);
        Assert.All(routes, route => Assert.Equal((NetworkMode.CustomHttpProxy, "http://127.0.0.1:23456"), (route.Mode, route.ProxyUrl)));
    }

    private void CloseScheduledRoots(Guid teamId, Guid scheduleId) => _bed.Store.Write(s =>
    {
        foreach (var t in s.Tickets.ListByTeam(teamId).Where(t => t.Title.StartsWith("[Расписание]") && !t.IsTerminal))
        {
            var version = t.Version;
            t.Status = TicketStatus.Done;
            t.Version++;
            s.Tickets.Update(t, version);
        }
        foreach (var run in s.Schedules.ListRuns(scheduleId, 10).Where(r => r.Status is ScheduleRunStatus.Running or ScheduleRunStatus.Queued))
        {
            run.Status = ScheduleRunStatus.Completed;
            s.Schedules.UpdateRun(run);
        }
        return 0;
    });

    private (Team Team, Dictionary<string, Agent> Agents, Guid Ticket) Worker()
    {
        var (team, a) = _bed.BuildTeam("Dev");
        var root = _bed.StartTask(team);
        return (team, a, Delegate(a["Root"], root, a["Dev"]));
    }

    private Guid Delegate(Agent lead, Ticket root, Agent to)
    {
        var ctx = _bed.ActAs(lead, root);
        return TestBed.ResultId(_bed.Exec(ctx, "CreateChildTicket", new
        {
            assigneeAgentId = to.Id, title = "Ждать API", description = "Дождаться доступности", acceptanceCriteria = "Готово",
        }));
    }

    private static ScheduleDraft Daily(Guid target, string cron) => new()
    {
        TargetAgentId = target, Name = "Утренняя рутина", Kind = ScheduleKind.CronTask, Cron = cron, TimeZoneId = "UTC",
        Payload = new ProbeDefinition { Instruction = "Разобрать утреннюю рутину" },
    };

    private static ScheduleDraft Watch(Guid owner, Guid ticket, string cron, bool stop, bool initial) => new()
    {
        TargetAgentId = owner, TicketId = ticket, Name = "API", Kind = ScheduleKind.ResourceWatch, Cron = cron, TimeZoneId = "UTC",
        Payload = new ProbeDefinition { Url = "https://api.example.org/health", StopOnSuccess = stop, NotifyInitialAvailable = initial },
    };
}
