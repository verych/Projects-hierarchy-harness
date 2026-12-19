using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Providers;

namespace Harness.Core.Runtime;

/// <summary>Card state: computed activity plus separate availability with reason and check time (spec 03 state model).</summary>
public sealed record AgentStatusView(
    Guid AgentId, AgentActivity Activity, string ActivityText, Availability Availability, string AvailabilityReason,
    DateTime? AvailabilityCheckedAt, int OpenTickets, DateTime? LastActivityAt, string? StopReason, bool PotentiallyActive);

public static class AgentStatus
{
    public static IReadOnlyList<AgentStatusView> ForTeam(IDataSession s, Guid teamId)
    {
        var agents = s.Teams.ListAgents(teamId, false);
        var runs = s.Runs.ListNonTerminal().Where(r => r.TeamId == teamId).ToLookup(r => r.AgentId);
        var tickets = s.Tickets.ListByTeam(teamId).Where(t => !t.IsTerminal).ToLookup(t => t.AssignedToAgentId);
        var availability = s.Settings.ListAvailability().ToDictionary(a => a.ProviderKey);
        return agents.Select(a => Build(s, a, runs[a.Id].ToList(), tickets[a.Id].ToList(), availability)).ToList();
    }

    private static AgentStatusView Build(IDataSession s, Agent a, List<AgentRun> runs, List<Ticket> open,
        IReadOnlyDictionary<string, AvailabilitySnapshot> availability)
    {
        var active = runs.FirstOrDefault(r => r.HoldsSlot);
        var waiting = runs.FirstOrDefault(r => r.Status == RunStatus.Waiting);
        var (activity, text) = !a.IsEnabled ? (AgentActivity.Disabled, "Отключён")
            : active is not null ? (AgentActivity.Running, active.Status == RunStatus.Running ? "Работает" : "Останавливается")
            : runs.Any(r => r.Status == RunStatus.Paused) ? (AgentActivity.Paused, "Пауза")
            : waiting?.WaitReason == "Ждёт подчинённых" ? (AgentActivity.WaitingForChildren, "Ждёт подчинённых")
            : waiting?.WaitReason == "Ждёт ответа руководителя" ? (AgentActivity.WaitingForParent, "Ждёт руководителя")
            : waiting is not null ? (AgentActivity.Idle, waiting.WaitReason ?? "Ждёт")
            : runs.Any(r => r.Status == RunStatus.RetryPending) ? (AgentActivity.Idle, "Ждёт повтора")
            : (AgentActivity.Idle, "Свободен");

        var cfg = AgentSnapshot.From(a);
        var key = ProviderRegistry.AccountKey(cfg.ProviderId, cfg.ProfileId);
        var snapshot = availability.GetValueOrDefault(key) ?? availability.Values.FirstOrDefault(v => v.ProviderKey.StartsWith(cfg.ProviderId + ":", StringComparison.Ordinal));
        var blocked = open.FirstOrDefault(t => t.Status == TicketStatus.Blocked);
        var last = s.Runs.ListByAgent(a.Id, 1).FirstOrDefault();
        return new AgentStatusView(a.Id, activity, text,
            snapshot?.Availability ?? Availability.Unknown, snapshot?.Reason ?? "Не проверялась", snapshot?.CheckedAt,
            open.Count, last?.LastProgressAt ?? last?.FinishedAt ?? last?.CreatedAt, blocked?.BlockReason,
            runs.Any(r => r.PotentiallyActive) || (last?.PotentiallyActive ?? false));
    }
}
