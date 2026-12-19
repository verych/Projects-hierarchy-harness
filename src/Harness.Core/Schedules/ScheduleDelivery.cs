using Harness.Core.Data;
using Harness.Core.Model;
using System.Text.Json;

namespace Harness.Core.Schedules;

public sealed partial class ScheduleService
{
    /// <summary>Revalidate live ownership and state at delivery, including after a slow probe.</summary>
    private static bool CanDeliver(IDataSession s, Schedule schedule, ScheduleRun run, DateTime now)
    {
        var problem = schedule.State != ScheduleState.Active ? "ScheduleInactive"
            : Ended(s, schedule, now) is not null ? "TargetUnavailable"
            : s.Teams.GetAgent(schedule.TargetAgentId) is not { IsEnabled: true, IsArchived: false } ? "TargetUnavailable"
            : s.Teams.GetTeam(schedule.TeamId) is not { IsArchived: false } ? "TargetUnavailable"
            : schedule.Kind == ScheduleKind.ResourceWatch && !schedule.CreatedByUser
                && !Allowed(s, JsonSerializer.Deserialize<ProbeDefinition>(schedule.PayloadJson, Json)!) ? "AccessDenied"
            : null;
        if (problem is null)
            return true;
        run.Status = ScheduleRunStatus.Skipped;
        run.ErrorCode = problem;
        run.FinishedAtUtc = now;
        s.Schedules.UpdateRun(run);
        return false;
    }

    /// <summary>Pause/cancel drops queued work and invalidates in-flight observations, even if resumed before they return.</summary>
    private static void InvalidatePending(IDataSession s, Schedule schedule, DateTime now)
    {
        foreach (var run in s.Schedules.ListRuns(schedule.Id, 500).Where(r =>
            r.Status == ScheduleRunStatus.Queued || schedule.Kind == ScheduleKind.ResourceWatch && r.Status == ScheduleRunStatus.Running))
        {
            run.Status = ScheduleRunStatus.Skipped;
            run.ErrorCode = "ScheduleInactive";
            run.FinishedAtUtc = now;
            s.Schedules.UpdateRun(run);
        }
    }
}
