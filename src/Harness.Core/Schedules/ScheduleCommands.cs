using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Schedules;

/// <summary>
/// Schedule commands of agents (spec 11 D13). Identity is the trusted run; a target is never taken on
/// trust: a watch is only for oneself inside the current ticket, a periodic instruction only for a direct
/// report inside a ticket this employee created for it. Everything is temporary (up to a day) and limited;
/// the whole team, the root or open-ended repeats need the user.
/// </summary>
public sealed class ScheduleCommands(ScheduleService schedules)
{
    public object Request(IDataSession s, RunContext ctx, Payload p)
    {
        var kind = Enum.Parse<ScheduleKind>(p.Enum("kind", nameof(ScheduleKind.ResourceWatch), nameof(ScheduleKind.IntervalTask), nameof(ScheduleKind.CronTask)));
        var name = p.Str("name", 200);
        var cron = p.OptStr("cron", 100);
        var interval = p.OptInt("intervalSeconds", 0, 0, 86400);
        var timeZone = p.OptStr("timeZoneId", 100) ?? "UTC";
        var ttl = p.OptInt("ttlMinutes", 0, 1, 1440);
        var maxChecks = p.OptInt("maxChecks", 0, 0, 10_000);
        var targetId = p.OptId("targetAgentId");
        var ticketId = p.OptId("ticketId");
        var probe = new ProbeDefinition
        {
            Type = p.OptStr("probeType", 10) ?? "http", Url = p.OptStr("url", 2000), Method = p.OptStr("method", 10) ?? "GET",
            Host = p.OptStr("host", 300), Port = p.OptInt("port", 0, 0, 65535) is var port and > 0 ? port : null,
            ExpectedStatus = p.OptStr("expectedStatus", 10) ?? "2xx", TimeoutSeconds = p.OptInt("timeoutSeconds", 10, 1, 60),
            SuccessThreshold = p.OptInt("successThreshold", 1, 1, 10), FailureThreshold = p.OptInt("failureThreshold", 1, 1, 10),
            StopOnSuccess = p.OptBool("stopOnSuccess", true), NotifyInitialAvailable = p.OptBool("notifyInitialAvailable", true),
            Instruction = p.OptStr("instruction", 20_000),
        };
        p.NoOtherFields();
        if (ttl == 0)
            throw HarnessException.Invalid("ttlMinutes обязателен: расписание сотрудника временное (до суток).");
        Guid target;
        Guid? ticket;
        if (kind == ScheduleKind.ResourceWatch)
        {
            if (targetId is { } other && other != ctx.Agent.Id)
                throw HarnessException.Denied("Наблюдение создаётся только для себя: о результате узнает ваш руководитель.");
            target = ctx.Agent.Id;
            ticket = ctx.Run.TicketId;
            if (interval is > 0 and < ScheduleService.MinIntervalSeconds)
                throw HarnessException.Invalid($"Интервал проверки не меньше {ScheduleService.MinIntervalSeconds} с.");
        }
        else
        {
            var report = targetId is { } t ? s.Teams.GetAgent(t) : null;
            if (report is null || report.ParentId != ctx.Agent.Id)
                throw HarnessException.Denied("Плановое поручение можно поставить только своему прямому подчинённому.");
            var child = ticketId is { } tid ? s.Tickets.Get(tid) : null;
            if (child is null || child.CreatedByAgentId != ctx.Agent.Id || child.AssignedToAgentId != report.Id || child.IsTerminal)
                throw HarnessException.Denied("Нужен открытый тикет, который вы поставили этому подчинённому.");
            if (interval is > 0 and < 300)
                throw HarnessException.Invalid("Плановые поручения не чаще раза в 5 минут.");
            target = report.Id;
            ticket = child.Id;
        }
        var created = schedules.Create(s, new ScheduleDraft
        {
            TargetAgentId = target, TicketId = ticket, Name = name, Kind = kind, Cron = cron, IntervalSeconds = interval == 0 ? null : interval,
            TimeZoneId = timeZone, Payload = probe, MissedRunPolicy = MissedRunPolicy.Skip, OverlapPolicy = OverlapPolicy.Skip,
            ExpiresAtUtc = s.Now.AddMinutes(ttl), MaxChecks = maxChecks == 0 ? null : maxChecks,
        }, ctx.Agent.Id, byUser: false, s.Now);
        return new { scheduleId = created.Id, nextDueUtc = created.NextDueUtc, expiresAtUtc = created.ExpiresAtUtc };
    }

    public object ListOwn(IDataSession s, RunContext ctx, Payload p)
    {
        p.NoOtherFields();
        return s.Schedules.ListByTeam(ctx.Agent.TeamId)
            .Where(x => x.CreatedByAgentId == ctx.Agent.Id || x.TargetAgentId == ctx.Agent.Id)
            .Select(x => View(x)).ToList();
    }

    public object Status(IDataSession s, RunContext ctx, Payload p)
    {
        var x = Own(s, ctx, p.Id("scheduleId"));
        p.NoOtherFields();
        return View(x, s.Schedules.ListRuns(x.Id, 10).Select(r => new { r.ScheduledForUtc, status = r.Status.ToString(), r.ErrorCode }));
    }

    public object SetState(IDataSession s, RunContext ctx, Payload p, ScheduleState state)
    {
        var id = p.Id("scheduleId");
        p.NoOtherFields();
        Own(s, ctx, id);
        var x = schedules.SetState(s, id, state, ctx.Agent.Id, byUser: false, s.Now);
        return new { scheduleId = x.Id, state = x.State.ToString() };
    }

    private static Schedule Own(IDataSession s, RunContext ctx, Guid id)
    {
        var x = s.Schedules.Get(id);
        if (x is null || x.CreatedByAgentId != ctx.Agent.Id && x.TargetAgentId != ctx.Agent.Id)
            throw HarnessException.NotFound("Расписание");
        return x;
    }

    private static object View(Schedule x, object? history = null)
    {
        var watch = x.WatchStateJson is { } json ? JsonSerializer.Deserialize<JsonElement>(json) : (JsonElement?)null;
        return new
        {
            scheduleId = x.Id, x.Name, kind = x.Kind.ToString(), state = x.State.ToString(), x.NextDueUtc, x.ExpiresAtUtc, x.ChecksDone,
            observed = watch?.GetProperty("observed").GetString(), history,
        };
    }
}
