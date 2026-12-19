using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.Core.Teams;

/// <summary>
/// Checks unfinished work in a fragment of the tree before a structural change (spec 02 topology
/// changes). Runs inside the same write transaction as the change, so no run can slip in between.
/// Pause, RetryPending or Interrupted do not unlock: a ticket stays non-terminal until finished or cancelled.
/// </summary>
public static class WorkGuard
{
    public static string? FindBlockingWork(IDataSession s, IReadOnlyCollection<Guid> agentIds)
    {
        var set = agentIds.ToHashSet();
        foreach (var id in set)
        {
            var assigned = s.Tickets.ListByAssignee(id).FirstOrDefault(t => !t.IsTerminal);
            if (assigned is not null)
                return $"Незавершённый тикет \"{assigned.Title}\" ({assigned.Status}) у затронутого сотрудника.";
            var created = s.Tickets.ListCreatedBy(id).FirstOrDefault(t => !t.IsTerminal);
            if (created is not null)
                return $"Незавершённое поручение \"{created.Title}\" ({created.Status}), выданное затронутым сотрудником.";
        }
        var run = s.Runs.ListNonTerminal().FirstOrDefault(r => set.Contains(r.AgentId));
        if (run is not null)
            return $"У затронутого сотрудника есть незавершённый запуск ({run.Status}).";
        return null;
    }
}
