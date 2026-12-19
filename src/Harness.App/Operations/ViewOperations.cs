using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Context;
using Harness.Core.Data;
using Harness.Core.Model;

namespace Harness.App.Operations;

/// <summary>
/// Read-only administrative views. Viewing never changes any agent context. Private history is a
/// separate explicit request ("agents.privateHistory"), never part of the global feed.
/// </summary>
public sealed class ViewOperations(HarnessRuntime rt)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("runtime.events", p =>
        {
            var q = new EventQuery
            {
                TeamId = p.OptId("teamId"), AgentId = p.OptId("agentId"), TicketId = p.OptId("ticketId"),
                AfterSequence = OptLong(p, "afterSequence"), BeforeSequence = OptLong(p, "beforeSequence"),
                MaxDetail = Enum.Parse<EventDetail>(p.OptStr("detail", 20) ?? "Detailed"),
                OnlyErrors = p.OptBool("onlyErrors", false), Search = p.OptStr("search", 200),
                Types = p.OptStr("types", 2000)?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Limit = p.OptInt("limit", 200, 1, 200),
            };
            p.NoOtherFields();
            return rt.Store.Read(s => new
            {
                events = s.Events.Query(q).Select(EventDto.From).ToList(),
                maxSequence = s.Events.MaxSequence(),
            });
        });
        d.Register("tickets.list", p =>
        {
            var team = p.Id("teamId");
            p.NoOtherFields();
            return rt.Store.Read(s => s.Tickets.ListByTeam(team).Select(t => TicketDto.From(t, s.Tickets.GetAction(t.Id))).ToList());
        });
        d.Register("tickets.get", p =>
        {
            var id = p.Id("ticketId");
            p.NoOtherFields();
            return rt.Store.Read(s => TicketDetails(s, id));
        });
        d.Register("agents.dialog", p =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            return rt.Store.Read(s => ParentDialog(s, agent));
        });
        d.Register("agents.runs", p =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            return rt.Store.Read(s => new
            {
                runs = s.Runs.ListByAgent(agent, 100).Select(RunDto.From).ToList(),
                sessions = s.Runs.ListSessions(agent).Select(x => new { x.Id, x.ProviderId, x.ModelKey, x.State, x.CreatedAt, x.UpdatedAt }).ToList(),
                summaries = s.History.ListSummaries(agent).Select(x => new { x.Version, x.CoversFromEntryId, x.CoversToEntryId, x.IsEstimate, x.CreatedAt }).ToList(),
                tools = s.Tools.ListInvocations(agent, null, 100),
                failures = s.Runs.ListFailures(agent, null, 50),
            });
        });
        d.Register("agents.privateHistory", p =>
        {
            var agent = p.Id("agentId");
            var after = OptLong(p, "afterId") ?? 0;
            p.NoOtherFields();
            return rt.Store.Read(s => new
            {
                entries = s.History.List(agent, after, 500),
                summaries = s.History.ListSummaries(agent),
                memory = s.History.GetMemory(agent)?.Content,
            });
        });
        d.Register("agents.context", p =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            // The exact logical input the next model call of this agent would get (admin view only).
            return rt.Store.Read(s =>
            {
                var a = s.Teams.GetAgent(agent) ?? throw HarnessException.NotFound("Сотрудник");
                // The input is per task: the open run's task, otherwise the last task the agent worked on.
                var runs = s.Runs.ListByAgent(agent, 50);
                var ticket = (runs.FirstOrDefault(r => !r.IsTerminal) ?? runs.FirstOrDefault())?.TicketId;
                var built = ContextBuilder.Build(s, agent, AgentSnapshot.From(a), 0, cards: rt.Cards, currentTicketId: ticket);
                return new { built.SystemPrompt, built.Messages, built.EstimatedTokens, built.IsEstimate };
            });
        });
        d.Register("chat.list", p =>
        {
            var team = p.Id("teamId");
            p.NoOtherFields();
            return rt.Store.Read(s => s.Tickets.ListByTeam(team).Where(t => t.Origin == TicketOrigin.User)
                .OrderBy(t => t.CreatedAt).Select(t => new
                {
                    ticket = TicketDto.From(t, s.Tickets.GetAction(t.Id)),
                    messages = s.Messages.ListByTicket(t.Id)
                        .Where(m => m.SenderKind == PartyKind.User || m.RecipientKind == PartyKind.User)
                        .Select(MessageDto.From).ToList(),
                }).ToList());
        });
        d.Register("recovery.state", p =>
        {
            p.NoOtherFields();
            var (state, leases) = rt.Store.Read(s =>
            {
                var state = new
                {
                    runs = s.Runs.ListNonTerminal().Select(RunDto.From).ToList(),
                    interrupted = s.Runs.ListByStatus(nameof(Core.Model.RunStatus.Interrupted), 100).Select(RunDto.From).ToList(),
                    blocked = s.Teams.ListTeams(false).SelectMany(t => s.Tickets.ListByTeam(t.Id))
                        .Where(t => t.Status == TicketStatus.Blocked).Select(t => TicketDto.From(t, s.Tickets.GetAction(t.Id))).ToList(),
                    unknownTools = s.Tools.ListInvocations(null, null, 500).Where(i => i.State == ToolInvocationState.OutcomeUnknown).ToList(),
                    potentiallyActive = s.Teams.ListTeams(false).SelectMany(t => s.Tickets.ListByTeam(t.Id)).SelectMany(t => s.Runs.ListByTicket(t.Id))
                        .Where(r => r.PotentiallyActive).Select(RunDto.From).ToList(),
                    pauses = s.Runs.ListActivePauses(),
                    writeFault = rt.Store.WriteFault,
                };
                var leases = s.Workspaces.ListAllActiveLeases()
                    .Select(l => new
                    {
                        leaseId = l.Id, path = l.Path, state = l.State, isWorktree = l.IsWorktree, ticketId = l.TicketId,
                        workspace = s.Workspaces.Get(l.WorkspaceId)?.Name ?? "",
                        agentName = s.Teams.GetAgent(l.AgentId)?.Name ?? "(удалён)",
                    }).ToList();
                return (state, leases);
            });
            // Git probes must stay outside any transaction.
            return new
            {
                state.runs, state.interrupted, state.blocked, state.unknownTools, state.potentiallyActive,
                state.pauses, state.writeFault,
                workspaces = leases.Select(l => new
                {
                    l.leaseId, l.workspace, l.agentName, l.ticketId, l.path, l.state,
                    dirtyState = rt.Workspaces.DirtyStateOf(l.path, l.isWorktree),
                }).ToList(),
            };
        });
    }

    private static object TicketDetails(IDataSession s, Guid id)
    {
        var t = s.Tickets.Get(id) ?? throw HarnessException.NotFound("Тикет");
        return new
        {
            ticket = TicketDto.From(t, s.Tickets.GetAction(t.Id)),
            messages = s.Messages.ListByTicket(id).Select(MessageDto.From).ToList(),
            children = s.Tickets.ListChildren(id).Select(c => TicketDto.From(c)).ToList(),
            dependencies = s.Tickets.ListDependencies(id),
            assignments = s.Tickets.ListAssignments(id),
            runs = s.Runs.ListByTicket(id).Select(RunDto.From).ToList(),
            failures = s.Runs.ListFailures(null, id, 50),
            artifacts = s.Tools.ListArtifactsByTicket(id).Select(a => new { a.Id, a.Name, a.Kind, a.Version, a.Sha256, a.OwnerAgentId, a.CreatedAt, preview = a.Content.Length > 4000 ? a.Content[..4000] : a.Content }).ToList(),
            budget = s.Tickets.GetBudget(t.RootTicketId),
        };
    }

    /// <summary>"С начальником": only messages on the edge between the agent and its manager (or the user for the root).</summary>
    private static object ParentDialog(IDataSession s, Guid agentId)
    {
        var agent = s.Teams.GetAgent(agentId) ?? throw HarnessException.NotFound("Сотрудник");
        // Current and earlier assignments of this agent; the archive keeps the participants of each message.
        var history = s.Tickets.ListByTeam(agent.TeamId)
            .Where(t => s.Tickets.ListAssignments(t.Id).Any(x => x.NewAgentId == agentId)).ToList();
        return history.OrderBy(t => t.CreatedAt).Select(t => new
        {
            ticket = TicketDto.From(t),
            current = t.AssignedToAgentId == agentId,
            messages = s.Messages.ListByTicket(t.Id).Where(m => m.SenderAgentId == agentId || m.RecipientAgentId == agentId)
                .Select(MessageDto.From).ToList(),
        }).ToList();
    }

    private static long? OptLong(Core.Commands.Payload p, string name)
    {
        var v = p.OptStr(name, 30);
        return v is null ? null : long.TryParse(v, out var n) ? n : throw HarnessException.Invalid($"Поле {name} должно быть числом в виде строки.");
    }
}
