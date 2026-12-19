using Harness.App.Bridge;
using Harness.Core;

namespace Harness.App.Operations;

/// <summary>User-owned Git projects and their writer assignments.</summary>
public sealed class WorkspaceOperations(HarnessRuntime rt)
{
    public void Register(BridgeDispatcher d)
    {
        d.Register("workspaces.list", p =>
        {
            var teamId = p.Id("teamId");
            p.NoOtherFields();
            return rt.Workspaces.List(teamId).Select(w => new { workspace = w,
                leases = rt.Workspaces.Leases(w.Id).Select(l => new { lease = l, dirtyState = rt.Workspaces.DirtyState(l) }).ToList() }).ToList();
        });
        d.Register("workspaces.createShared", p =>
        {
            var teamId = p.Id("teamId");
            var name = p.Str("name", 200);
            var path = p.Str("repositoryPath", 1000);
            p.NoOtherFields();
            return rt.Workspaces.CreateShared(teamId, name, path);
        });
        d.Register("workspaces.createInPlace", p =>
        {
            var teamId = p.Id("teamId");
            var name = p.Str("name", 200);
            var path = p.Str("repositoryPath", 1000);
            p.NoOtherFields();
            return rt.Workspaces.CreateInPlace(teamId, name, path);
        });
        d.Register("workspaces.createWorktreeProject", p =>
        {
            var teamId = p.Id("teamId");
            var name = p.Str("name", 200);
            var path = p.Str("repositoryPath", 1000);
            var worktreeRoot = p.Str("worktreeRoot", 1000);
            p.NoOtherFields();
            return rt.Workspaces.CreateWorktreeProject(teamId, name, path, worktreeRoot);
        });
        d.Register("workspaces.runs", p =>
        {
            var teamId = p.Id("teamId");
            p.NoOtherFields();
            return rt.Store.Read(s => s.Runs.ListNonTerminal()
                .Where(r => r.Status is Core.Model.RunStatus.Queued or Core.Model.RunStatus.Running
                    or Core.Model.RunStatus.Waiting or Core.Model.RunStatus.Paused or Core.Model.RunStatus.RetryPending)
                .Where(r => s.Teams.GetAgent(r.AgentId)?.TeamId == teamId)
                .Select(r => new { r.Id, r.AgentId, r.TicketId, r.AssignmentEpoch,
                    agentName = s.Teams.GetAgent(r.AgentId)!.Name }).ToList());
        });
        d.Register("workspaces.acquireWriter", p =>
        {
            var workspaceId = p.Id("workspaceId");
            var runId = p.Id("runId");
            p.NoOtherFields();
            return rt.Workspaces.AcquireSharedWriter(workspaceId, runId);
        });
        d.Register("workspaces.acquireWorktree", p =>
        {
            var workspaceId = p.Id("workspaceId");
            var runId = p.Id("runId");
            p.NoOtherFields();
            return rt.Workspaces.AcquireWorktree(workspaceId, runId);
        });
        d.Register("workspaces.changes", p =>
        {
            var leaseId = p.Id("leaseId");
            p.NoOtherFields();
            return rt.Workspaces.Changes(leaseId);
        });
        d.Register("workspaces.integrate", p =>
        {
            var leaseId = p.Id("leaseId");
            p.NoOtherFields();
            return rt.WorkspaceIntegration.Integrate(leaseId);
        });
        d.Register("workspaces.finishRelease", p =>
        {
            var leaseId = p.Id("leaseId");
            var discard = p.OptBool("discardChanges", false);
            p.NoOtherFields();
            rt.WorkspaceIntegration.FinishRelease(leaseId, discard);
            return true;
        });
        d.Register("workspaces.releaseWriter", p =>
        {
            var leaseId = p.Id("leaseId");
            p.NoOtherFields();
            rt.Workspaces.ReleaseStopped(leaseId);
            return true;
        });
    }
}
