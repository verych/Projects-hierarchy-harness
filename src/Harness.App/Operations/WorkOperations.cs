using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Tickets;

namespace Harness.App.Operations;

/// <summary>User actions in the workspace: chat with the root, ticket decisions, pause/resume/cancel. All audited ByUser.</summary>
public sealed class WorkOperations(HarnessRuntime rt)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("tasks.start", p =>
        {
            var team = p.Id("teamId");
            var brief = new NewTicket(p.Str("title", 300), p.OptStr("description") ?? "", p.OptStr("acceptanceCriteria", 10000) ?? "");
            p.NoOtherFields();
            return TicketDto.From(rt.Runs.StartTask(team, brief));
        });
        d.Register("tasks.reply", p =>
        {
            var ticket = p.Id("rootTicketId");
            var text = p.Str("text");
            p.NoOtherFields();
            rt.Runs.ReplyToRoot(ticket, text);
            return true;
        });
        d.Register("tasks.accept", p =>
        {
            var ticket = p.Id("rootTicketId");
            var comment = p.OptStr("comment", 4000) ?? "";
            p.NoOtherFields();
            rt.Runs.AcceptRoot(ticket, comment);
            return true;
        });
        d.Register("tasks.return", p =>
        {
            var ticket = p.Id("rootTicketId");
            var comments = p.Str("comments", 8000);
            p.NoOtherFields();
            rt.Runs.ReturnRoot(ticket, comments);
            return true;
        });
        d.Register("tickets.action", p =>
        {
            var ticket = p.Id("ticketId");
            var kind = Enum.Parse<TicketActionKind>(p.Enum("action", "Cancel", "Fail", "Reassign"));
            var reason = p.Str("reason", 2000);
            var newAgent = p.OptId("newAgentId");
            p.NoOtherFields();
            rt.Runs.RequestTicketAction(ticket, kind, reason, newAgent);
            return true;
        });
        d.Register("tickets.retry", p =>
        {
            var ticket = p.Id("ticketId");
            var ack = p.OptBool("acknowledgeUnknown", false);
            p.NoOtherFields();
            return new { ticketId = rt.Runs.Retry(ticket, ack) };
        });
        d.Register("tickets.raiseBudget", p =>
        {
            var root = p.Id("rootTicketId");
            var runs = p.OptInt("extraRuns", 0, 0, 10_000);
            var tickets = p.OptInt("extraTickets", 0, 0, 10_000);
            var retries = p.OptInt("extraRetries", 0, 0, 1000);
            var minutes = p.OptInt("extraMinutes", 0, 0, 100_000);
            p.NoOtherFields();
            rt.Runs.RaiseBudget(root, runs, tickets, retries, minutes);
            return true;
        });
        d.Register("runtime.pause", p => Scope(p, rt.Runs.Pause));
        d.Register("runtime.resume", p => Scope(p, rt.Runs.Resume));
        d.Register("runtime.confirmStopped", p =>
        {
            var run = p.Id("runId");
            p.NoOtherFields();
            rt.Runs.ConfirmStopped(run);
            return true;
        });
    }

    private object Scope(Core.Commands.Payload p, Action<PauseScopeKind, Guid> action)
    {
        var kind = Enum.Parse<PauseScopeKind>(p.Enum("scope", "Team", "Ticket"));
        var id = p.Id("scopeId");
        p.NoOtherFields();
        action(kind, id);
        rt.Scheduler.Wake();
        return true;
    }
}
