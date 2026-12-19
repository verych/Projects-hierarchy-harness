using System.Runtime.Versioning;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools;

/// <summary>A path the run may touch: Allow executes, Ask needs a one-time user approval first.</summary>
public sealed record PathDecision(PathGuard.Resolved Path, Access Access, long PolicyVersion, PermissionPolicy Policy);

/// <summary>
/// The single permission decision point for every broker tool (spec 12 section 4.1). Order: trusted run
/// identity and current assignment, current policy version, protected paths, explicit deny of the most
/// specific folder, then Ask or Allow. Unknown is Deny. Transports and UI never decide on their own.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PermissionEvaluator(IHarnessStore store, IReadOnlyList<string> protectedRoots,
    Func<IDataSession, RunContext, string, string?>? writeGuard = null)
{
    public IReadOnlyList<string> ProtectedRoots => protectedRoots;

    public bool IsProtected(string fullPath) => protectedRoots.Any(root =>
        PathGuard.IsInside(PathGuard.Normalize(root), fullPath) || PathGuard.IsInside(fullPath, PathGuard.Normalize(root)));

    public PathDecision ResolvePath(Guid runId, string operation, string path, Need need, long? expectedPolicy = null)
    {
        var (context, policy) = store.Read(s =>
        {
            var current = ToolRunAccess.RequireRunning(s, runId);
            var rights = s.Settings.GetPolicy(current.Agent.Id);
            ToolRunAccess.RequireTool(rights, operation);
            if (expectedPolicy is { } version && rights.Version != version)
                throw HarnessException.Denied("Права изменились до выполнения инструмента.");
            return (current, rights);
        });
        var resolved = PathGuard.Resolve(path, policy.Folders, need);
        RequireNotProtected(resolved.FullPath);
        if (need != Need.Read)
        {
            if (resolved.FullPath.Split(Path.DirectorySeparatorChar).Any(p => p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                throw new HarnessException("ProtectedPath", "Каталог .git изменяется только Git-инструментами.");
            if (writeGuard is not null && store.Read(s => writeGuard(s, context, resolved.FullPath)) is { } problem)
                throw HarnessException.Busy(problem);
        }
        return new PathDecision(resolved, resolved.Access, policy.Version, policy);
    }

    /// <summary>Application data, agents' private folders and secrets are never reachable, whatever a grant says.</summary>
    public void RequireNotProtected(string fullPath)
    {
        foreach (var root in protectedRoots)
            if (PathGuard.IsInside(PathGuard.Normalize(root), fullPath) || PathGuard.IsInside(fullPath, PathGuard.Normalize(root)))
                throw new HarnessException("ProtectedPath", "Внутренние данные приложения недоступны файловым инструментам.");
    }

    /// <summary>Strictest of several decisions: any Ask makes the whole operation Ask.</summary>
    public static Access Combine(params Access[] decisions) =>
        decisions.Any(d => d == Access.Deny) ? Access.Deny : decisions.Any(d => d == Access.Ask) ? Access.Ask : Access.Allow;
}
