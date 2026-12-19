using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Schedules;

namespace Harness.App.Operations;

/// <summary>"Расписания" (spec 11 D12): create, pause, resume, run now, cancel, history, preview and allowed hosts.</summary>
public sealed class ScheduleOperations(HarnessRuntime rt)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("schedules.list", p =>
        {
            var teamId = p.Id("teamId");
            p.NoOtherFields();
            return rt.Store.Read(s => s.Schedules.ListByTeam(teamId).Select(x => new
            {
                x.Id, x.Name, kind = x.Kind.ToString(), state = x.State.ToString(), x.TargetAgentId,
                targetName = s.Teams.GetAgent(x.TargetAgentId)?.Name, x.TicketId, x.CronExpression, x.IntervalSeconds, x.TimeZoneId,
                x.NextDueUtc, x.LastScheduledForUtc, x.ExpiresAtUtc, x.ChecksDone, x.CreatedByUser, x.WatchStateJson, x.PayloadJson,
                missedRunPolicy = x.MissedRunPolicy.ToString(), overlapPolicy = x.OverlapPolicy.ToString(),
                notify = s.Teams.GetAgent(x.TargetAgentId)?.ParentId is { } parent ? s.Teams.GetAgent(parent)?.Name : "пользователь",
            }).ToList());
        });
        d.Register("schedules.create", p =>
        {
            var draft = new ScheduleDraft
            {
                TargetAgentId = p.Id("targetAgentId"), TicketId = p.OptId("ticketId"), Name = p.Str("name", 200),
                Kind = Enum.Parse<ScheduleKind>(p.Enum("kind", nameof(ScheduleKind.CronTask), nameof(ScheduleKind.IntervalTask), nameof(ScheduleKind.ResourceWatch))),
                Cron = p.OptStr("cron", 100), IntervalSeconds = p.OptInt("intervalSeconds", 0, 0, 7 * 86400) is var i and > 0 ? i : null,
                TimeZoneId = p.OptStr("timeZoneId", 100) ?? TimeZoneInfo.Local.Id,
                Payload = p.Obj<ProbeDefinition>("payload", BridgeDispatcher.Strict),
                MissedRunPolicy = Enum.Parse<MissedRunPolicy>(p.OptStr("missedRunPolicy", 40) ?? nameof(MissedRunPolicy.Skip)),
                OverlapPolicy = Enum.Parse<OverlapPolicy>(p.OptStr("overlapPolicy", 40) ?? nameof(OverlapPolicy.Skip)),
                MaxLatenessSeconds = p.OptInt("maxLatenessSeconds", 0, 0, 7 * 86400) is var l and > 0 ? l : null,
                ExpiresAtUtc = p.OptInt("ttlHours", 0, 0, 24 * 365) is var h and > 0 ? DateTime.UtcNow.AddHours(h) : null,
                MaxChecks = p.OptInt("maxChecks", 0, 0, 1_000_000) is var m and > 0 ? m : null,
            };
            p.NoOtherFields();
            var created = rt.Schedules.Create(draft, null, byUser: true, DateTime.UtcNow);
            rt.Scheduler.Wake();
            return created.Id;
        });
        d.Register("schedules.setState", p =>
        {
            var id = p.Id("scheduleId");
            var state = Enum.Parse<ScheduleState>(p.Enum("state", nameof(ScheduleState.Active), nameof(ScheduleState.Paused), nameof(ScheduleState.Cancelled)));
            p.NoOtherFields();
            return rt.Schedules.SetState(id, state, null, byUser: true, DateTime.UtcNow).State.ToString();
        });
        d.Register("schedules.runNow", p =>
        {
            var id = p.Id("scheduleId");
            p.NoOtherFields();
            rt.Schedules.RunNow(id, DateTime.UtcNow);
            rt.Scheduler.Wake();
            return true;
        });
        d.Register("schedules.history", p =>
        {
            var id = p.Id("scheduleId");
            p.NoOtherFields();
            return rt.Store.Read(s => s.Schedules.ListRuns(id, 100));
        });
        d.Register("schedules.preview", p =>
        {
            var cron = p.OptStr("cron", 100);
            var interval = p.OptInt("intervalSeconds", 0, 0, 7 * 86400);
            var zone = p.OptStr("timeZoneId", 100) ?? TimeZoneInfo.Local.Id;
            p.NoOtherFields();
            var tz = ScheduleCalendar.Zone(zone);
            return rt.Schedules.Preview(cron, interval > 0 ? interval : null, zone, DateTime.UtcNow)
                .Select(t => new { utc = t, local = TimeZoneInfo.ConvertTimeFromUtc(t, tz).ToString("yyyy-MM-dd HH:mm (ddd)") }).ToList();
        });
        d.Register("schedules.allowedHosts", p =>
        {
            var value = p.OptStr("value", 5000);
            p.NoOtherFields();
            return rt.Store.Write(s =>
            {
                if (value is not null)
                    s.Settings.Set(ScheduleService.AllowedHostsKey, value);
                return new { hosts = ScheduleService.AllowedHosts(s), localZone = TimeZoneInfo.Local.Id };
            });
        });
    }
}
