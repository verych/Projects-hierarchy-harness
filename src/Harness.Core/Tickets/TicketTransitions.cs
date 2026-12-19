using Harness.Core.Model;
using static Harness.Core.Model.TicketStatus;

namespace Harness.Core.Tickets;

/// <summary>Explicit transition table of spec 04 section 7.2. Who may initiate is checked by the callers.</summary>
public static class TicketTransitions
{
    private static readonly Dictionary<TicketStatus, TicketStatus[]> Allowed = new()
    {
        [New] = [Assigned, Cancelled, Failed],
        [Assigned] = [InProgress, Blocked, Assigned, Cancelled, Failed],
        [InProgress] = [Review, Blocked, Assigned, Cancelled, Failed],
        [Blocked] = [Assigned, InProgress, Review, Cancelled, Failed],
        [Review] = [Done, Assigned, Blocked, Cancelled, Failed],
        [Done] = [],
        [Failed] = [],
        [Cancelled] = [],
    };

    public static bool IsAllowed(TicketStatus from, TicketStatus to) => Allowed[from].Contains(to);

    public static void Require(Ticket t, TicketStatus to)
    {
        if (!IsAllowed(t.Status, to))
            throw HarnessException.Invalid($"Переход тикета из {t.Status} в {to} не допускается.");
    }

    public static bool IsUnfinished(TicketStatus s) => s is New or Assigned or InProgress or Blocked or Review;
}
