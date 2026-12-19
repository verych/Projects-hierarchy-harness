using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Teams;

namespace Harness.App.Operations;

/// <summary>Designer operations: teams, agents, layout, capabilities for the inspector.</summary>
public sealed class TeamOperations(HarnessRuntime rt)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("teams.list", p =>
        {
            p.NoOtherFields();
            return rt.Store.Read(s => s.Teams.ListTeams(false).Select(t => new { t.Id, t.Name, t.RootAgentId, t.Version }).ToList());
        });
        d.Register("teams.get", p => GetTeam(p.Id("teamId"), p));
        d.Register("teams.create", p =>
        {
            var name = p.Str("name", 200);
            p.NoOtherFields();
            return GetTeam(rt.Teams.CreateTeam(name).Id, null);
        });
        d.Register("teams.rename", p =>
        {
            var id = p.Id("teamId");
            var name = p.Str("name", 200);
            p.NoOtherFields();
            rt.Teams.RenameTeam(id, name);
            return true;
        });
        d.Register("teams.archive", p =>
        {
            var id = p.Id("teamId");
            p.NoOtherFields();
            rt.Teams.ArchiveTeam(id);
            return true;
        });
        d.Register("agents.add", p =>
        {
            var parent = p.Id("parentId");
            var name = p.Str("name", 200);
            var role = p.OptStr("role", 200) ?? "";
            p.NoOtherFields();
            return AgentDto.From(rt.Teams.AddAgent(parent, name, role), null);
        });
        d.Register("agents.update", p => AgentDto.From(rt.Teams.UpdateAgent(ReadUpdate(p)), null));
        d.Register("agents.checkMove", p =>
        {
            var id = p.Id("agentId");
            var parent = p.Id("newParentId");
            p.NoOtherFields();
            return new { problem = rt.Teams.CheckMove(id, parent) };
        });
        d.Register("agents.move", p =>
        {
            var id = p.Id("agentId");
            var parent = p.Id("newParentId");
            p.NoOtherFields();
            rt.Teams.MoveAgent(id, parent);
            return true;
        });
        d.Register("agents.archive", p =>
        {
            var id = p.Id("agentId");
            var mode = p.Enum("mode", "subtree", "reparentChildren");
            p.NoOtherFields();
            rt.Teams.ArchiveAgent(id, mode == "subtree");
            return true;
        });
        d.Register("agents.duplicate", p =>
        {
            var id = p.Id("agentId");
            p.NoOtherFields();
            return AgentDto.From(rt.Teams.DuplicateSettings(id), null);
        });
        d.Register("agents.setLayout", p =>
        {
            var positions = p.Obj<List<CanvasPosition>>("positions", BridgeDispatcher.Strict);
            p.NoOtherFields();
            rt.Teams.SetLayout(positions.Take(5000).ToList());
            return true;
        });
        d.Register("agents.capabilities", p =>
        {
            var providerId = p.Str("providerId", 32);
            var profileId = p.OptId("profileId");
            p.NoOtherFields();
            return rt.Store.Read(s =>
            {
                var probe = new Agent { Id = Guid.Empty, ProviderId = providerId, ProfileId = profileId };
                var profile = rt.Providers.ResolveProfile(s, probe);
                return new
                {
                    profile = profile is null ? null : new { profile.Id, profile.Name, profile.IsConfirmed },
                    capabilities = rt.Providers.Capabilities(s, probe),
                    profiles = s.Settings.ListProfiles().Where(x => x.ProviderId == providerId).Select(x => new { x.Id, x.Name }).ToList(),
                };
            });
        });
    }

    private TeamDto GetTeam(Guid teamId, Core.Commands.Payload? p)
    {
        p?.NoOtherFields();
        return rt.Store.Read(s =>
        {
            var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
            var status = AgentStatus.ForTeam(s, teamId).ToDictionary(x => x.AgentId);
            var agents = s.Teams.ListAgents(teamId, false).Select(a => AgentDto.From(a, status.GetValueOrDefault(a.Id))).ToList();
            return new TeamDto(team.Id, team.Name, team.RootAgentId, team.Version, agents);
        });
    }

    private static AgentUpdate ReadUpdate(Core.Commands.Payload p)
    {
        var update = p.Obj<AgentUpdate>("agent", BridgeDispatcher.Strict);
        p.NoOtherFields();
        return update;
    }
}
