using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;
using Harness.Core.Runtime;
using Harness.Core.Tickets;

namespace Harness.Core.Schedules;

/// <summary>Everything the user or an agent sets when creating a schedule; validated by <see cref="ScheduleService.Create"/>.</summary>
public sealed record ScheduleDraft
{
    public Guid TargetAgentId { get; init; }
    public Guid? TicketId { get; init; }
    public string Name { get; init; } = "";
    public ScheduleKind Kind { get; init; }
    public string? Cron { get; init; }
    public int? IntervalSeconds { get; init; }
    public string TimeZoneId { get; init; } = "UTC";
    public ProbeDefinition Payload { get; init; } = new();
    public MissedRunPolicy MissedRunPolicy { get; init; } = MissedRunPolicy.Skip;
    public OverlapPolicy OverlapPolicy { get; init; } = OverlapPolicy.Skip;
    public int? MaxLatenessSeconds { get; init; }
    public DateTime? ExpiresAtUtc { get; init; }
    public int? MaxChecks { get; init; }
}

/// <summary>
/// One local scheduler loop over SQLite (spec 11 D2, D8): a short transaction reserves the occurrence
/// (unique ScheduleId + ScheduledForUtc) and moves NextDueUtc; after commit the occurrence is delivered
/// through the existing tickets and queue, deduplicated by ScheduleRunId. Resource watches probe without
/// any LLM and notify the owner's direct manager once per transition. Works only while the application runs.
/// </summary>
public sealed partial class ScheduleService(IHarnessStore store, RuntimeLog log, TicketWorkflow workflow, Mailbox mail, Func<AppLimits> limits,
    ProviderRegistry providers, Func<string, string?>? secrets = null)
{
    public const string AllowedHostsKey = "schedules.allowedHosts";
    /// <summary>A slot this late still counts as on time: one scheduler pass plus a margin.</summary>
    public static readonly TimeSpan OnTime = TimeSpan.FromSeconds(90);
    public const int MinIntervalSeconds = 60;
    public const int MaxActivePerAgent = 10;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly ConcurrentDictionary<Guid, Task> _probes = new();

    /// <summary>Test hook: replaces the network probe.</summary>
    internal Func<ProbeDefinition, EffectiveNetwork, CancellationToken, Task<ProbeResult>>? Probe { get; set; }

    public Schedule Create(ScheduleDraft d, Guid? byAgentId, bool byUser, DateTime now) => store.Write(s => Create(s, d, byAgentId, byUser, now));

    /// <summary>Inside the caller's transaction (agent commands run in the command transaction).</summary>
    public Schedule Create(IDataSession s, ScheduleDraft d, Guid? byAgentId, bool byUser, DateTime now)
    {
        var target = s.Teams.GetAgent(d.TargetAgentId) ?? throw HarnessException.NotFound("Сотрудник");
        if (target.IsArchived)
            throw HarnessException.Invalid("Сотрудник в архиве.");
        if (string.IsNullOrWhiteSpace(d.Name) || d.Name.Length > 200)
            throw HarnessException.Invalid("Название расписания обязательно (до 200 символов).");
        if ((d.Cron is null) == (d.IntervalSeconds is null))
            throw HarnessException.Invalid("Задайте либо cron, либо интервал.");
        if (d.IntervalSeconds is < MinIntervalSeconds or > 7 * 86400)
            throw HarnessException.Invalid($"Интервал от {MinIntervalSeconds} секунд до недели.");
        if (d.Cron is { } cron)
            ScheduleCalendar.Cron(cron);
        ScheduleCalendar.Zone(d.TimeZoneId);
        var ticket = d.TicketId is { } tid ? s.Tickets.Get(tid) ?? throw HarnessException.NotFound("Тикет") : null;
        if (ticket is not null && (ticket.IsTerminal || ticket.AssignedToAgentId != target.Id))
            throw HarnessException.Invalid("Тикет закрыт или назначен другому сотруднику.");
        var team = s.Teams.GetTeam(target.TeamId)!;
        switch (d.Kind)
        {
            case ScheduleKind.ResourceWatch:
                ValidateProbe(d.Payload);
                if (ticket is null)
                    throw HarnessException.Invalid("Наблюдение за ресурсом привязывается к тикету сотрудника-владельца.");
                if (!byUser && !Allowed(s, d.Payload))
                    throw HarnessException.Denied("Адрес проверки не входит в разрешённые пользователем для наблюдений.");
                break;
            default:
                if (string.IsNullOrWhiteSpace(d.Payload.Instruction) || d.Payload.Instruction.Length > 20_000)
                    throw HarnessException.Invalid("Нужен текст поручения.");
                if (team.RootAgentId != target.Id && ticket is null)
                    throw HarnessException.Invalid("Поручение не корневому сотруднику привязывается к его открытому тикету.");
                break;
        }
        if (!byUser)
        {
            if (d.ExpiresAtUtc is not { } expires || expires > now.AddDays(1) || expires <= now)
                throw HarnessException.Denied("Сотрудник может создать только временное расписание со сроком до суток.");
            if (s.Schedules.ListActive().Count(x => x.CreatedByAgentId == byAgentId && x.State == ScheduleState.Active) >= MaxActivePerAgent)
                throw HarnessException.Denied($"Не больше {MaxActivePerAgent} активных расписаний на сотрудника.");
        }
        var schedule = new Schedule
        {
            Id = Guid.NewGuid(), TeamId = target.TeamId, TargetAgentId = target.Id, TicketId = ticket?.Id, CreatedByAgentId = byAgentId,
            CreatedByUser = byUser, Name = d.Name.Trim(), Kind = d.Kind, CronExpression = d.Cron?.Trim(), IntervalSeconds = d.IntervalSeconds,
            AnchorUtc = d.IntervalSeconds is null ? null : now, TimeZoneId = d.TimeZoneId, PayloadJson = JsonSerializer.Serialize(d.Payload, Json),
            State = ScheduleState.Active, MissedRunPolicy = d.MissedRunPolicy, OverlapPolicy = d.OverlapPolicy, MaxLatenessSeconds = d.MaxLatenessSeconds,
            ExpiresAtUtc = d.ExpiresAtUtc, MaxChecks = d.MaxChecks, CreatedAtUtc = now, UpdatedAtUtc = now, Version = 1,
        };
        schedule.NextDueUtc = ScheduleCalendar.Next(schedule, now);
        s.Schedules.Insert(schedule);
        log.Emit(s, new EventScope(target.TeamId, target.Id, ticket?.Id), "ScheduleCreated",
            $"Создано расписание «{schedule.Name}» для {target.Name}", byUser: byUser,
            details: new { schedule.Id, kind = schedule.Kind.ToString(), schedule.CronExpression, schedule.IntervalSeconds, schedule.TimeZoneId });
        return schedule;
    }

    /// <summary>Pause, resume or cancel. Agents may only touch schedules they created or that watch for them.</summary>
    public Schedule SetState(Guid id, ScheduleState state, Guid? byAgentId, bool byUser, DateTime now) =>
        store.Write(s => SetState(s, id, state, byAgentId, byUser, now));

    public Schedule SetState(IDataSession s, Guid id, ScheduleState state, Guid? byAgentId, bool byUser, DateTime now)
    {
        var x = s.Schedules.Get(id) ?? throw HarnessException.NotFound("Расписание");
        if (!byUser && x.CreatedByAgentId != byAgentId && x.TargetAgentId != byAgentId)
            throw HarnessException.Denied("Это расписание создано не этим сотрудником.");
        if (x.State is ScheduleState.Completed or ScheduleState.Expired or ScheduleState.Cancelled)
            throw HarnessException.Invalid("Расписание уже завершено.");
        var expected = x.Version;
        x.State = state;
        if (state == ScheduleState.Active)
            x.NextDueUtc = ScheduleCalendar.Next(x, now); // resume never replays what passed during the pause
        x.UpdatedAtUtc = now;
        x.Version++;
        s.Schedules.Update(x, expected);
        if (state != ScheduleState.Active)
            InvalidatePending(s, x, now);
        log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, x.TicketId), state == ScheduleState.Paused ? "SchedulePaused" : "ScheduleChanged",
            $"Расписание «{x.Name}»: {state}", byUser: byUser);
        return x;
    }

    /// <summary>After a restart an interrupted probe has no result; it is recorded, not repeated for that slot.</summary>
    public int Recover(DateTime now) => store.Write(s =>
    {
        var count = 0;
        foreach (var run in s.Schedules.ListRunsByStatus(ScheduleRunStatus.Running, 500).Where(r => r.TicketId is null))
        {
            run.Status = ScheduleRunStatus.Interrupted;
            run.FinishedAtUtc = now;
            s.Schedules.UpdateRun(run);
            count++;
        }
        return count;
    });

    /// <summary>"Выполнить сейчас": one extra occurrence at this second, through the same queue and dedupe.</summary>
    public void RunNow(Guid id, DateTime now) => store.Write(s =>
    {
        var x = s.Schedules.Get(id) ?? throw HarnessException.NotFound("Расписание");
        if (x.State != ScheduleState.Active)
            throw HarnessException.Invalid("Запустить сейчас можно только активное расписание.");
        return s.Schedules.TryInsertRun(NewRun(x, now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond)), now));
    });

    /// <summary>One scheduler pass: reserve due occurrences, close finished ones, deliver queued ones.</summary>
    public void Tick(DateTime now)
    {
        foreach (var id in store.Read(s => s.Schedules.ListDue(now, 50).Select(x => x.Id).ToList()))
        {
            try
            {
                store.Write(s => Reserve(s, id, now));
            }
            catch (ConcurrencyException)
            {
                // Edited meanwhile: the next pass sees the new state.
            }
        }
        CloseFinished(now);
        Deliver(now);
    }

    /// <summary>Waits for watch probes started by <see cref="Tick"/> (tests, orderly shutdown).</summary>
    public Task WhenProbesIdleAsync() => Task.WhenAll(_probes.Values);

    public IReadOnlyList<DateTime> Preview(string? cron, int? intervalSeconds, string timeZoneId, DateTime now) =>
        ScheduleCalendar.Preview(new Schedule
        {
            CronExpression = cron, IntervalSeconds = intervalSeconds, AnchorUtc = intervalSeconds is null ? null : now, TimeZoneId = timeZoneId,
        }, now);

    private int Reserve(IDataSession s, Guid id, DateTime now)
    {
        var x = s.Schedules.Get(id);
        if (x is not { State: ScheduleState.Active, NextDueUtc: { } due } || due > now)
            return 0;
        var expected = x.Version;
        if (Ended(s, x, now) is { } end)
        {
            x.State = end.State;
            x.NextDueUtc = null;
            x.Version++;
            x.UpdatedAtUtc = now;
            s.Schedules.Update(x, expected);
            log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, x.TicketId), "ScheduleExpired", $"Расписание «{x.Name}» завершено: {end.Why}");
            return 0;
        }
        var (latest, count) = ScheduleCalendar.Due(x, due.AddTicks(-1), now);
        var slot = latest ?? due;
        var lateness = now - slot;
        var run = lateness <= OnTime || x.MissedRunPolicy switch
        {
            MissedRunPolicy.RunOnceImmediately => true,
            MissedRunPolicy.RunLatestWithinGrace => lateness <= TimeSpan.FromSeconds(x.MaxLatenessSeconds ?? 4 * 3600),
            _ => false,
        };
        var missed = run ? count - 1 : count;
        if (missed > 0)
            log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, x.TicketId), "ScheduleMissed",
                $"Расписание «{x.Name}»: пропущено срабатываний {missed} (приложение не работало или компьютер спал)", EventSeverity.Warning,
                details: new { missed, policy = x.MissedRunPolicy.ToString(), latest = slot });
        if (run)
        {
            var open = s.Schedules.ListRuns(x.Id, 20).Where(r => r.Status is ScheduleRunStatus.Queued or ScheduleRunStatus.Running).ToList();
            var occurrence = NewRun(x, slot, now);
            if (open.Count > 0 && (x.OverlapPolicy == OverlapPolicy.Skip || open.Any(r => r.Status == ScheduleRunStatus.Queued)))
            {
                occurrence.Status = ScheduleRunStatus.Skipped;
                occurrence.ErrorCode = "Overlap";
                occurrence.FinishedAtUtc = now;
                log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, x.TicketId), "ScheduledRunSkipped",
                    $"Расписание «{x.Name}»: предыдущее срабатывание ещё выполняется, это пропущено", detail: EventDetail.Detailed);
            }
            s.Schedules.TryInsertRun(occurrence);
        }
        x.LastScheduledForUtc = slot;
        x.NextDueUtc = ScheduleCalendar.Next(x, now);
        x.UpdatedAtUtc = now;
        x.Version++;
        s.Schedules.Update(x, expected);
        return 0;
    }

    private void CloseFinished(DateTime now) => store.Write(s =>
    {
        foreach (var run in s.Schedules.ListRunsByStatus(ScheduleRunStatus.Running, 200).Where(r => r.TicketId is not null))
        {
            var ticket = s.Tickets.Get(run.TicketId!.Value);
            if (ticket is null || !(ticket.IsTerminal || ticket.Status is TicketStatus.Review))
                continue;
            run.Status = ticket.Status is TicketStatus.Failed or TicketStatus.Cancelled ? ScheduleRunStatus.Failed : ScheduleRunStatus.Completed;
            run.FinishedAtUtc = now;
            s.Schedules.UpdateRun(run);
        }
        return 0;
    });

    private void Deliver(DateTime now)
    {
        foreach (var run in store.Read(s => s.Schedules.ListRunsByStatus(ScheduleRunStatus.Queued, 100)))
        {
            var schedule = store.Read(s => s.Schedules.Get(run.ScheduleId))!;
            if (schedule.Kind == ScheduleKind.ResourceWatch)
            {
                if (!_probes.ContainsKey(schedule.Id) && store.Write(s => Claim(s, run.Id, now)))
                {
                    var task = Task.Run(() => WatchAsync(schedule, run.Id));
                    _probes[schedule.Id] = task;
                    // Register cleanup after insertion: an immediately completed probe cannot leave
                    // a completed task in the dictionary and block this watch forever.
                    _ = task.ContinueWith(_ => _probes.TryRemove(new KeyValuePair<Guid, Task>(schedule.Id, task)),
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                continue;
            }
            store.Write(s => DeliverTask(s, schedule.Id, run.Id, now));
        }
    }

    private static bool Claim(IDataSession s, Guid runId, DateTime now)
    {
        var run = s.Schedules.ListRunsByStatus(ScheduleRunStatus.Queued, 500).FirstOrDefault(r => r.Id == runId);
        if (run is null)
            return false;
        if (!CanDeliver(s, s.Schedules.Get(run.ScheduleId)!, run, now))
            return false;
        run.Status = ScheduleRunStatus.Running;
        run.StartedAtUtc = now;
        s.Schedules.UpdateRun(run);
        return true;
    }

    /// <summary>
    /// A cron/interval occurrence: a new root task for the root employee, or a system message into the
    /// target's open ticket. Ticket creation and the occurrence update share one transaction (dedupe).
    /// </summary>
    private int DeliverTask(IDataSession s, Guid scheduleId, Guid runId, DateTime now)
    {
        var x = s.Schedules.Get(scheduleId)!;
        var run = s.Schedules.ListRuns(scheduleId, 200).FirstOrDefault(r => r.Id == runId);
        if (run is not { Status: ScheduleRunStatus.Queued, TicketId: null })
            return 0;
        if (!CanDeliver(s, x, run, now))
            return 0;
        if (s.Schedules.ListRuns(scheduleId, 20).Any(r => r.Status == ScheduleRunStatus.Running && r.Id != runId))
            return 0; // QueueOne: the waiting occurrence starts after the current one finished
        var payload = JsonSerializer.Deserialize<ProbeDefinition>(x.PayloadJson, Json)!;
        var target = s.Teams.GetAgent(x.TargetAgentId);
        var team = s.Teams.GetTeam(x.TeamId);
        var local = TimeZoneInfo.ConvertTimeFromUtc(run.ScheduledForUtc, ScheduleCalendar.Zone(x.TimeZoneId));
        string? problem = target is null || target.IsArchived || !target.IsEnabled ? "сотрудник отключён или в архиве"
            : team is null || team.IsArchived ? "команда в архиве" : null;
        if (problem is null && team!.RootAgentId == target!.Id && x.TicketId is null)
        {
            var ticket = workflow.CreateRoot(s, team, new NewTicket($"[Расписание] {x.Name}",
                $"{payload.Instruction}\n\nПлановое поручение расписания «{x.Name}» на {local:yyyy-MM-dd HH:mm} ({x.TimeZoneId}).",
                "Отчёт по плановому поручению"), limits());
            run.TicketId = ticket.Id;
            run.Status = ScheduleRunStatus.Running;
        }
        else if (problem is null && x.TicketId is { } tid && s.Tickets.Get(tid) is { } open && !open.IsTerminal && open.AssignedToAgentId == target!.Id)
        {
            mail.ToAssignee(s, open, PartyKind.System, null, MessageKind.Info,
                $"[Расписание «{x.Name}», {local:yyyy-MM-dd HH:mm}] {payload.Instruction}");
            run.Status = ScheduleRunStatus.Completed;
            run.FinishedAtUtc = now;
        }
        else
        {
            problem ??= "тикет расписания закрыт или передан другому сотруднику";
            run.Status = ScheduleRunStatus.Failed;
            run.ErrorCode = "TargetUnavailable";
            run.FinishedAtUtc = now;
            run.SafeDetailsJson = JsonSerializer.Serialize(new { problem });
        }
        run.StartedAtUtc = now;
        s.Schedules.UpdateRun(run);
        log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, run.TicketId ?? x.TicketId),
            run.Status == ScheduleRunStatus.Failed ? "ScheduledRunFailed" : "ScheduleTriggered",
            run.Status == ScheduleRunStatus.Failed ? $"Расписание «{x.Name}» не сработало: {problem}" : $"Сработало расписание «{x.Name}»",
            run.Status == ScheduleRunStatus.Failed ? EventSeverity.Warning : EventSeverity.Info,
            details: new { scheduleId = x.Id, runId = run.Id, scheduledFor = run.ScheduledForUtc, delaySeconds = (now - run.ScheduledForUtc).TotalSeconds });
        return 0;
    }

    private async Task WatchAsync(Schedule x, Guid runId)
    {
        var payload = JsonSerializer.Deserialize<ProbeDefinition>(x.PayloadJson, Json)!;
        var (network, allowlist) = store.Read(s =>
        {
            var owner = s.Teams.GetAgent(x.TargetAgentId)!;
            // The owner's own network profile at the moment of the check (spec 11 E6).
            var route = NetworkProfiles.Resolve(NetworkProfiles.ForAgent(s, owner.Id), providers.ResolveProfile(s, owner), NetworkProfiles.ForApp(s), secrets);
            return (route, AllowedHosts(s));
        });
        var origin = payload.Url is { } u && Uri.TryCreate(u, UriKind.Absolute, out var parsed) ? parsed : null;
        Func<string, int, bool> allowed = (host, port) => x.CreatedByUser && (origin?.Port ?? payload.Port) == port
            && string.Equals(origin?.Host ?? payload.Host, host, StringComparison.OrdinalIgnoreCase)
            || ResourceProbe.Matches(allowlist, host, port);
        ProbeResult result;
        try
        {
            result = Probe is { } fake ? await fake(payload, network, CancellationToken.None)
                : await ResourceProbe.RunAsync(payload, network, allowed, CancellationToken.None);
        }
        catch (Exception ex)
        {
            result = new ProbeResult(ResourceState.ProbeError, ex.GetType().Name);
        }
        var now = DateTime.UtcNow;
        try
        {
            store.Write(s => Observe(s, x.Id, runId, payload, result, now));
        }
        catch (ConcurrencyException)
        {
            // The schedule changed meanwhile (paused, cancelled): this observation is dropped, nothing was notified.
        }
    }

    /// <summary>State transition, notification and occurrence completion in one transaction: a retry never notifies twice.</summary>
    private int Observe(IDataSession s, Guid scheduleId, Guid runId, ProbeDefinition payload, ProbeResult result, DateTime now)
    {
        var x = s.Schedules.Get(scheduleId)!;
        var run = s.Schedules.ListRuns(scheduleId, 50).First(r => r.Id == runId);
        if (run.Status != ScheduleRunStatus.Running)
            return 0;
        if (!CanDeliver(s, x, run, now))
            return 0;
        var expected = x.Version;
        var before = x.WatchStateJson is { } json ? JsonSerializer.Deserialize<WatchState>(json, Json)! : new WatchState();
        var successes = result.State == ResourceState.Available ? before.ConsecutiveSuccesses + 1 : 0;
        var failures = result.State == ResourceState.Unavailable ? before.ConsecutiveFailures + 1 : 0;
        var observed = result.State switch
        {
            ResourceState.Available when successes >= Math.Max(1, payload.SuccessThreshold) => ResourceState.Available,
            ResourceState.Unavailable when failures >= Math.Max(1, payload.FailureThreshold) => ResourceState.Unavailable,
            ResourceState.ProbeError when before.Observed == ResourceState.Unknown => ResourceState.ProbeError,
            _ => before.Observed,
        };
        var transition = $"{before.Observed}->{observed}";
        var notify = observed == ResourceState.Available && before.Observed != ResourceState.Available
            && (before.Observed == ResourceState.Unavailable || payload.NotifyInitialAvailable);
        var state = before with
        {
            Observed = observed, LastCheckedAtUtc = now, ConsecutiveSuccesses = successes, ConsecutiveFailures = failures,
            LastChangedAtUtc = observed != before.Observed ? now : before.LastChangedAtUtc, LastEvidence = result.Evidence,
            LastNotifiedTransition = notify ? transition : before.LastNotifiedTransition,
        };
        x.WatchStateJson = JsonSerializer.Serialize(state, Json);
        x.ChecksDone++;
        if (notify)
        {
            Notify(s, x, result, now);
            if (payload.StopOnSuccess)
            {
                x.State = ScheduleState.Completed;
                x.NextDueUtc = null;
            }
        }
        x.UpdatedAtUtc = now;
        x.Version++;
        s.Schedules.Update(x, expected);
        run.Status = ScheduleRunStatus.Completed;
        run.FinishedAtUtc = now;
        run.SafeDetailsJson = JsonSerializer.Serialize(new { state = result.State.ToString(), result.Evidence, notified = notify });
        s.Schedules.UpdateRun(run);
        // Quiet checks stay in the schedule history; the timeline gets only changes (spec 11 D12).
        log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, x.TicketId), "ResourceChecked", $"Проверка «{x.Name}»: {result.State}",
            detail: observed != before.Observed ? EventDetail.Brief : EventDetail.Diagnostic, details: new { result.Evidence, transition });
        return 0;
    }

    /// <summary>A system message to the owner's current direct manager through the owner's ticket; for the root, to the user.</summary>
    private void Notify(IDataSession s, Schedule x, ProbeResult result, DateTime now)
    {
        var ticket = s.Tickets.Get(x.TicketId!.Value)!;
        var owner = s.Teams.GetAgent(x.TargetAgentId)!;
        var text = $"[Системная проверка ресурса, сотрудник {owner.Name}] Условие выполнено: «{x.Name}» доступен. {result.Evidence}. " +
                   $"Время {now:yyyy-MM-dd HH:mm:ss} UTC. Это сообщение харнеса, а не отчёт сотрудника.";
        mail.ToCreator(s, ticket, PartyKind.System, null, MessageKind.Info, text);
        log.Emit(s, new EventScope(x.TeamId, x.TargetAgentId, ticket.Id), "WatchConditionMet", $"Ресурс доступен: «{x.Name}»",
            details: new { scheduleId = x.Id, result.Evidence, managerAgentId = owner.ParentId });
    }

    /// <summary>Why an active schedule ends now: TTL, check limit, closed or reassigned ticket, archived owner.</summary>
    private static (ScheduleState State, string Why)? Ended(IDataSession s, Schedule x, DateTime now)
    {
        if (x.ExpiresAtUtc is { } expires && expires <= now)
            return (ScheduleState.Expired, "истёк срок");
        if (x.MaxChecks is { } max && x.ChecksDone >= max)
            return (ScheduleState.Expired, "достигнут лимит проверок");
        if (s.Teams.GetAgent(x.TargetAgentId) is not { IsArchived: false })
            return (ScheduleState.Cancelled, "сотрудник в архиве");
        if (x.TicketId is { } tid && s.Tickets.Get(tid) is { } t && (t.IsTerminal || t.AssignedToAgentId != x.TargetAgentId))
            return (ScheduleState.Cancelled, "тикет закрыт или передан другому");
        return null;
    }

    private static ScheduleRun NewRun(Schedule x, DateTime slot, DateTime now) => new()
    {
        Id = Guid.NewGuid(), ScheduleId = x.Id, ScheduledForUtc = slot, CreatedAtUtc = now, Status = ScheduleRunStatus.Queued,
    };

    private static void ValidateProbe(ProbeDefinition p)
    {
        if (p.Type == "http")
        {
            if (!Uri.TryCreate(p.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw HarnessException.Invalid("Для HTTP-проверки нужен адрес http(s)://...");
            if (p.Method is not ("GET" or "HEAD"))
                throw HarnessException.Invalid("Проверка ресурса делает только GET или HEAD.");
            if (uri.UserInfo.Length > 0)
                throw HarnessException.Invalid("Логин и пароль не пишутся в адрес проверки.");
        }
        else if (p.Type != "tcp" || string.IsNullOrWhiteSpace(p.Host) || p.Port is not (> 0 and < 65536))
            throw HarnessException.Invalid("Тип проверки: http (url) или tcp (host, port).");
        if (p.TimeoutSeconds is < 1 or > 60 || p.SuccessThreshold is < 1 or > 10 || p.FailureThreshold is < 1 or > 10)
            throw HarnessException.Invalid("Тайм-аут проверки 1-60 с, пороги 1-10.");
        if (!(p.ExpectedStatus is "2xx" or "3xx" or "4xx" || int.TryParse(p.ExpectedStatus, out var code) && code is >= 100 and < 600))
            throw HarnessException.Invalid("Ожидаемый статус: 2xx или код вроде 200.");
    }

    private static bool Allowed(IDataSession s, ProbeDefinition p)
    {
        var hosts = AllowedHosts(s);
        return p.Type == "tcp" ? ResourceProbe.Matches(hosts, p.Host!, p.Port!.Value)
            : Uri.TryCreate(p.Url, UriKind.Absolute, out var uri) && ResourceProbe.Matches(hosts, uri.Host, uri.Port);
    }

    public static IReadOnlyList<string> AllowedHosts(IDataSession s) =>
        (s.Settings.Get(AllowedHostsKey) ?? "").Split([',', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
