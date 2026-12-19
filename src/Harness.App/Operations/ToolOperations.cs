using Harness.App.Bridge;
using Harness.Core;
using Harness.Core.Model;
using Harness.Core.Tools;

namespace Harness.App.Operations;

/// <summary>Per-agent permissions and approvals of concrete dangerous operations.</summary>
public sealed class ToolOperations(HarnessRuntime rt, PolicyEditor policies, string runtimeFolder)
{
    private Core.Tools.Files.FileBackupStore Backups() => rt.Backups ?? throw HarnessException.Invalid("Резервные копии недоступны в этой установке.");

    public void Register(BridgeDispatcher d)
    {
        d.Register("policies.get", p =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            return policies.Get(agent);
        });
        d.Register("policies.save", p =>
        {
            var agent = p.Id("agentId");
            var draft = new PermissionPolicy
            {
                Folders = p.Obj<List<FolderRule>>("folders", BridgeDispatcher.Strict),
                Git = p.Obj<GitRules>("git", BridgeDispatcher.Strict),
                ShellProfiles = p.Obj<List<string>>("shellProfiles", BridgeDispatcher.Strict),
                Mode = Enum.Parse<ExecutionMode>(p.Enum("mode", nameof(ExecutionMode.BrokerOnly), nameof(ExecutionMode.BrokerPlusSandbox),
                    nameof(ExecutionMode.NoTools))),
                MaxBackupBytesPerRun = p.OptLong("maxBackupBytesPerRun", PermissionPolicy.DefaultBackupBytesPerRun, 1, PolicyEditor.MaxBackupBytesLimit),
                MaxToolOutputBytes = p.OptInt("maxToolOutputBytes", PermissionPolicy.DefaultToolOutputBytes, 4096, 4 * 1024 * 1024),
            };
            var version = p.OptInt("expectedVersion", 0, 0, int.MaxValue);
            p.NoOtherFields();
            return policies.Save(agent, draft, version);
        });
        d.Register("teams.folders.get", p =>
        {
            var team = p.Id("teamId");
            p.NoOtherFields();
            return policies.GetTeamFolders(team);
        });
        d.Register("teams.folders.save", p =>
        {
            var team = p.Id("teamId");
            var folders = p.Obj<List<TeamFolder>>("folders", BridgeDispatcher.Strict);
            p.NoOtherFields();
            return policies.SaveTeamFolders(team, folders);
        });
        d.Register("tools.modeStatus", p =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            return rt.ToolModes.Status(agent);
        });
        d.Register("tools.checkMode", async (p, ct) =>
        {
            var agent = p.Id("agentId");
            p.NoOtherFields();
            return await rt.ToolModes.CheckAsync(agent, ct);
        });
        d.Register("approvals.list", p =>
        {
            p.NoOtherFields();
            // Everything the user needs for one decision (spec 13 section 15): who, under whom, which task,
            // the exact object, the diff or manifest and whether a backup will be taken.
            var pending = rt.Approvals.Pending();
            return rt.Store.Read(s => pending.Select(a =>
            {
                var agent = s.Teams.GetAgent(a.AgentId);
                var parent = agent?.ParentId is { } pid ? s.Teams.GetAgent(pid) : null;
                var invocation = a.ToolInvocationId is { } iid ? s.Tools.GetInvocation(iid) : null;
                return new
                {
                    a.Id, a.AgentId, a.TicketId, a.RunId, a.Tool, a.Description, a.Preview, a.CreatedAt, a.ExpiresAt,
                    agentName = agent?.Name, parentName = parent?.Name ?? "пользователь", ticketTitle = s.Tickets.Get(a.TicketId)?.Title,
                    target = invocation?.Target, arguments = invocation?.SafeArgsJson,
                    backup = a.Preview.Contains("резервная копия", StringComparison.OrdinalIgnoreCase),
                };
            }).ToList());
        });
        d.Register("shell.status", p =>
        {
            p.NoOtherFields();
            var shell = rt.Shell;
            return new
            {
                profiles = shell?.Profiles.Select(x => new { x.Id, x.Description, x.Executable, admitted = shell.IsAdmitted(x.Id) }).ToList(),
                evidence = shell?.Evidence(),
                packageCache = shell?.PackageCache,
                packageCacheShared = shell?.PackageCacheShared() == true,
            };
        });
        d.Register("shell.sharePackageCache", async (p, ct) =>
        {
            var share = p.OptBool("share", true);
            p.NoOtherFields();
            var shell = rt.Shell ?? throw HarnessException.Invalid("ShellRunner недоступен на этой платформе.");
            await shell.SharePackageCacheAsync(share, ct);
            return new { packageCacheShared = shell.PackageCacheShared() };
        });
        d.Register("shell.verify", async (p, ct) =>
        {
            p.NoOtherFields();
            var shell = rt.Shell ?? throw HarnessException.Invalid("ShellRunner недоступен на этой платформе.");
            Directory.CreateDirectory(runtimeFolder);
            return await shell.VerifyAsync(runtimeFolder, ct);
        });
        d.Register("tools.reconcile", p =>
        {
            var id = p.Id("invocationId");
            p.NoOtherFields();
            return (rt.Reconciler ?? throw HarnessException.Invalid("Сверка недоступна в этой установке.")).Reconcile(id);
        });
        d.Register("backups.list", p =>
        {
            var limit = p.OptInt("limit", 100, 1, 500);
            var path = p.OptStr("path", 1000);
            p.NoOtherFields();
            return rt.Store.Read(s => s.Tools.ListBackups(null, path, limit));
        });
        d.Register("backups.preview", p =>
        {
            var id = p.Id("backupId");
            p.NoOtherFields();
            return Backups().Preview(id);
        });
        d.Register("backups.restore", async (p, ct) =>
        {
            var id = p.Id("backupId");
            var overwrite = p.OptBool("overwriteChanges", false);
            p.NoOtherFields();
            return await Backups().RestoreAsync(id, overwrite, ct);
        });
        d.Register("approvals.decide", p =>
        {
            var id = p.Id("approvalId");
            var approve = p.OptBool("approve", false);
            p.NoOtherFields();
            rt.Approvals.Decide(id, approve);
            rt.Scheduler.Wake();
            return true;
        });
    }
}
