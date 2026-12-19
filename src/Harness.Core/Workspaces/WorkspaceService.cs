using System.Runtime.Versioning;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tools;

namespace Harness.Core.Workspaces;

/// <summary>Registers Git projects and grants durable write ownership per assignment.</summary>
public sealed class WorkspaceService(IHarnessStore store, RuntimeLog log, IReadOnlyList<string> protectedRoots)
{
    [SupportedOSPlatform("windows")]
    public Workspace CreateShared(Guid teamId, string name, string repositoryPath)
        => Create(teamId, name, repositoryPath, null);

    [SupportedOSPlatform("windows")]
    public Workspace CreateWorktreeProject(Guid teamId, string name, string repositoryPath, string worktreeRoot)
        => Create(teamId, name, repositoryPath, worktreeRoot);

    /// <summary>Mode "in place": no write owner, every change carries expectedVersion and gets Conflict instead of overwriting.</summary>
    [SupportedOSPlatform("windows")]
    public Workspace CreateInPlace(Guid teamId, string name, string repositoryPath)
        => Create(teamId, name, repositoryPath, null, inPlace: true);

    [SupportedOSPlatform("windows")]
    private Workspace Create(Guid teamId, string name, string repositoryPath, string? worktreeRoot, bool inPlace = false)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200)
            throw HarnessException.Invalid("Название проекта обязательно (не более 200 символов).");
        var root = PathGuard.ValidateGrantRoot(repositoryPath);
        var trees = worktreeRoot is null ? null : PathGuard.ValidateGrantRoot(worktreeRoot);
        if (trees is not null && Overlaps(root, trees))
            throw HarnessException.Invalid("Каталог worktree должен находиться вне исходного репозитория.");
        if (protectedRoots.Any(p => Overlaps(PathGuard.Normalize(p), root)))
            throw HarnessException.Denied("Репозиторий пересекается с данными приложения или личными каталогами агентов.");
        if (trees is not null && protectedRoots.Any(p => Overlaps(PathGuard.Normalize(p), trees)))
            throw HarnessException.Denied("Каталог worktree пересекается с данными приложения или личными каталогами агентов.");
        var commit = GitRepositoryProbe.BaseCommit(root); // no process inside the SQLite transaction
        return store.Write(s =>
        {
            var team = s.Teams.GetTeam(teamId) ?? throw HarnessException.NotFound("Команда");
            if (team.IsArchived)
                throw HarnessException.Denied("Нельзя добавить проект архивной команде.");
            if (s.Workspaces.ListAll().Any(w => Overlaps(w.RepositoryPath, root)
                || trees is not null && (Overlaps(w.RepositoryPath, trees) || w.WorktreeRoot is not null && Overlaps(w.WorktreeRoot, trees))
                || w.WorktreeRoot is not null && Overlaps(w.WorktreeRoot, root)))
                throw HarnessException.Conflict("Этот каталог пересекается с уже зарегистрированным проектом.");
            var workspace = new Workspace
            {
                Id = Guid.NewGuid(), TeamId = teamId, Name = name.Trim(), RepositoryPath = root,
                UseWorktrees = trees is not null, InPlace = inPlace, WorktreeRoot = trees, BaseCommit = commit, CreatedAt = s.Now,
            };
            s.Workspaces.Insert(workspace);
            log.Emit(s, new EventScope(teamId), EventTypes.WorkspaceChanged,
                $"Добавлен проект {workspace.Name}", byUser: true,
                details: new { workspace.Id, path = root, trees, commit, inPlace });
            return workspace;
        });
    }

    public IReadOnlyList<Workspace> List(Guid teamId) => store.Read(s => s.Workspaces.ListByTeam(teamId));

    public IReadOnlyList<WorkspaceLease> Leases(Guid workspaceId) => store.Read(s => s.Workspaces.ListActiveLeases(workspaceId));

    private const int MaxToolResults = 200;

    /// <summary>Change report of one lease: Git status/diff outside any transaction plus the tool journal of the assignment.</summary>
    [SupportedOSPlatform("windows")]
    public WorkspaceChanges Changes(Guid leaseId)
    {
        var (lease, workspace, tools) = store.Read(s =>
        {
            var lease = s.Workspaces.ListAllActiveLeases().FirstOrDefault(l => l.Id == leaseId)
                ?? throw HarnessException.NotFound("Владение каталогом");
            var workspace = s.Workspaces.Get(lease.WorkspaceId)!;
            var tools = s.Tools.ListInvocationsByTicket(lease.TicketId, lease.AssignmentEpoch, MaxToolResults)
                .Select(t => new WorkspaceToolResult(t.Id, t.Tool, t.State.ToString(), t.ResultSummary, t.ResultTruncated))
                .ToList();
            return (lease, workspace, tools);
        });
        var baseCommit = lease.BaseCommit ?? workspace.BaseCommit ?? "HEAD";
        var (files, filesTruncated) = GitRepositoryProbe.ChangedFiles(lease.Path);
        var filesView = files.Select(e => new WorkspaceFileChange(e[..2], e[3..])).ToList();
        string? diff = null;
        var diffTruncated = false;
        string? diffError = null;
        try
        {
            var (raw, truncated) = GitRepositoryProbe.Diff(lease.Path, baseCommit);
            // The user's own repository is shown to the user, but masking stays on for stored secrets.
            diff = RuntimeLog.Truncate(log.Masker.Apply(raw), GitRepositoryProbe.MaxDiffChars);
            diffTruncated = truncated;
        }
        catch (HarnessException ex)
        {
            diffError = ex.Message;
        }
        return new WorkspaceChanges(lease.Id, workspace.Id, lease.Path, lease.BaseCommit ?? workspace.BaseCommit,
            filesView, filesTruncated, diff, diffTruncated, diffError, tools);
    }

    [SupportedOSPlatform("windows")]
    public string DirtyState(WorkspaceLease lease) => !lease.IsWorktree ? "NotApplicable" : GitRepositoryProbe.DirtyState(lease.Path);

    /// <summary>Dirty state of any lease path, usable without loading the lease itself (recovery view).</summary>
    [SupportedOSPlatform("windows")]
    public string DirtyStateOf(string path, bool isWorktree) => !isWorktree ? "NotApplicable" : GitRepositoryProbe.DirtyState(path);

    /// <summary>Record intent before invoking Git. Interrupted creation remains visible for inspection.</summary>
    [SupportedOSPlatform("windows")]
    public WorkspaceLease AcquireWorktree(Guid workspaceId, Guid runId)
    {
        // A new worktree starts from the current HEAD, not the registration commit, so ordinary commits in the
        // source repository do not make every later worktree stale. Git runs outside the SQLite transaction.
        var repository = store.Read(s => s.Workspaces.Get(workspaceId))?.RepositoryPath
            ?? throw HarnessException.NotFound("Проект");
        string? head = null;
        string? headError = null;
        try { head = GitRepositoryProbe.BaseCommit(repository); }
        catch (HarnessException ex) { headError = ex.Message; }
        var lease = store.Write(s =>
        {
            var workspace = s.Workspaces.Get(workspaceId) ?? throw HarnessException.NotFound("Проект");
            if (!workspace.UseWorktrees || workspace.WorktreeRoot is null || workspace.BaseCommit is null)
                throw HarnessException.Invalid("Для проекта не настроены отдельные worktree.");
            var run = s.Runs.Get(runId) ?? throw HarnessException.NotFound("Запуск");
            var path = Path.Combine(workspace.WorktreeRoot, $"{run.TicketId:N}-e{run.AssignmentEpoch}");
            var agent = ValidateAssignment(s, workspace, run, path);
            var existing = s.Workspaces.ListActiveLeases(workspaceId).FirstOrDefault(l =>
                l.AgentId == agent.Id && l.TicketId == run.TicketId && l.AssignmentEpoch == run.AssignmentEpoch);
            if (existing is { State: "Active" }) return existing;
            if (existing is not null)
                throw HarnessException.Busy("Создание или освобождение worktree требует проверки пользователем.");
            if (Directory.Exists(path) || File.Exists(path))
                throw HarnessException.Conflict("Целевой путь worktree уже существует.");
            if (head is null)
                throw HarnessException.Invalid($"Не удалось прочитать текущий commit репозитория: {headError}");
            var created = new WorkspaceLease
            {
                Id = Guid.NewGuid(), WorkspaceId = workspaceId, AgentId = agent.Id,
                TicketId = run.TicketId, AssignmentEpoch = run.AssignmentEpoch, Path = path,
                Branch = $"harness/{workspace.Id:N}/{run.TicketId:N}-e{run.AssignmentEpoch}",
                IsWorktree = true, State = "Creating", BaseCommit = head, CreatedAt = s.Now,
            };
            s.Workspaces.InsertLease(created);
            log.Emit(s, EventScope.Of(run), EventTypes.WorkspaceChanged,
                "Создание worktree начато", byUser: true, details: new { created.Id, created.Path, created.Branch });
            return created;
        });
        if (lease.State == "Active") return lease;
        try
        {
            var workspace = store.Read(s => s.Workspaces.Get(workspaceId)!);
            GitRepositoryProbe.AddWorktree(workspace.RepositoryPath, lease.Path, lease.Branch!, lease.BaseCommit!);
            return store.Write(s =>
            {
                var current = s.Workspaces.ListActiveLeases(workspaceId).Single(l => l.Id == lease.Id);
                current.State = "Active";
                s.Workspaces.UpdateLease(current);
                log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
                    "Worktree готов к записи", byUser: true, details: new { lease.Id, lease.Path, lease.Branch });
                return current;
            });
        }
        catch
        {
            store.Write(s =>
            {
                var current = s.Workspaces.ListActiveLeases(workspaceId).FirstOrDefault(l => l.Id == lease.Id);
                if (current is not null) { current.State = "NeedsInspection"; s.Workspaces.UpdateLease(current); }
                return 0;
            });
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    public WorkspaceLease AcquireSharedWriter(Guid workspaceId, Guid runId) => store.Write(s =>
    {
        var workspace = s.Workspaces.Get(workspaceId) ?? throw HarnessException.NotFound("Проект");
        if (workspace.UseWorktrees)
            throw HarnessException.Invalid("Для этого проекта нужен отдельный worktree.");
        if (workspace.InPlace)
            throw HarnessException.Invalid("Проект в режиме «на месте»: владелец записи не назначается, конфликты ловятся по версии файла.");
        var run = s.Runs.Get(runId) ?? throw HarnessException.NotFound("Запуск");
        var agent = ValidateAssignment(s, workspace, run, workspace.RepositoryPath);

        var active = s.Workspaces.ListAllActiveLeases().Where(l => Overlaps(l.Path, workspace.RepositoryPath)).ToList();
        if (active.Count == 1 && active[0] is { } existing
            && existing.WorkspaceId == workspaceId && existing.AgentId == agent.Id
            && existing.TicketId == run.TicketId && existing.AssignmentEpoch == run.AssignmentEpoch
            && existing.State == "Active")
            return existing;
        if (active.Count != 0)
            throw HarnessException.Busy("Общий каталог уже занят другим исполнителем или ждёт освобождения.");

        var lease = new WorkspaceLease
        {
            Id = Guid.NewGuid(), WorkspaceId = workspaceId, AgentId = agent.Id,
            TicketId = run.TicketId, AssignmentEpoch = run.AssignmentEpoch,
            Path = workspace.RepositoryPath, IsWorktree = false, State = "Active", CreatedAt = s.Now,
        };
        s.Workspaces.InsertLease(lease);
        log.Emit(s, EventScope.Of(run), EventTypes.WorkspaceChanged,
            $"{agent.Name} получил запись в проект {workspace.Name}", byUser: true,
            details: new { workspaceId, lease.Id });
        return lease;
    });

    [SupportedOSPlatform("windows")]
    private static Agent ValidateAssignment(IDataSession s, Workspace workspace, AgentRun run, string writablePath)
    {
        var agent = s.Teams.GetAgent(run.AgentId) ?? throw HarnessException.NotFound("Сотрудник");
        var ticket = s.Tickets.Get(run.TicketId) ?? throw HarnessException.NotFound("Тикет");
        if (run.IsTerminal || run.Status is RunStatus.Cancelling or RunStatus.PauseRequested
            || agent.IsArchived || !agent.IsEnabled || ticket.IsTerminal
            || ticket.AssignedToAgentId != agent.Id || ticket.AssignmentEpoch != run.AssignmentEpoch
            || s.Tickets.GetAction(ticket.Id) is not null)
            throw HarnessException.Denied("Назначение запуска неактуально или работа останавливается.");
        if (agent.TeamId != workspace.TeamId)
            throw HarnessException.Denied("Сотрудник и проект принадлежат разным командам.");
        var policy = s.Settings.GetPolicy(agent.Id);
        if (!ToolCatalog.IsGranted(policy, "fs_write"))
            throw HarnessException.Denied("Сотруднику не разрешена запись файлов.");
        var grant = PathGuard.Resolve(writablePath, policy.Folders, Need.Write);
        if (!string.Equals(grant.FullPath, writablePath, StringComparison.OrdinalIgnoreCase))
            throw HarnessException.Denied("Нет права записи в каталог проекта.");
        return agent;
    }

    /// <summary>Called in the same transaction that records a WriteFile intent.</summary>
    [SupportedOSPlatform("windows")]
    public string? CheckWrite(IDataSession s, RunContext ctx, string path)
    {
        var workspace = s.Workspaces.ListAll().FirstOrDefault(w => PathGuard.IsInside(w.RepositoryPath, path)
            || w.WorktreeRoot is not null && PathGuard.IsInside(w.WorktreeRoot, path));
        if (workspace is null)
            return null; // ordinary non-Git folders still use the per-agent policy and approval
        if (workspace.UseWorktrees && PathGuard.IsInside(workspace.RepositoryPath, path))
            return "В режиме worktree запись в исходный репозиторий запрещена.";
        var gitRoot = workspace.UseWorktrees
            ? s.Workspaces.ListActiveLeases(workspace.Id).FirstOrDefault(l => PathGuard.IsInside(l.Path, path))?.Path
            : workspace.RepositoryPath;
        if (gitRoot is not null && Path.GetRelativePath(gitRoot, path).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0]
            .Equals(".git", StringComparison.OrdinalIgnoreCase))
            return "Файловый инструмент не изменяет общую инфраструктуру Git.";
        if (workspace.InPlace)
            return null; // several writers; the per-agent policy, expectedVersion and backups guard each change
        var leases = s.Workspaces.ListActiveLeases(workspace.Id).Where(l => PathGuard.IsInside(l.Path, path)).ToList();
        var lease = leases.Count == 1 ? leases[0] : null;
        if (lease is { State: "Active" } && lease.AgentId == ctx.Agent.Id && lease.TicketId == ctx.Run.TicketId
            && lease.AssignmentEpoch == ctx.Run.AssignmentEpoch && PathGuard.IsInside(lease.Path, path))
            return null;
        return "Запись в проект требует активного владения этим каталогом для текущего назначения.";
    }

    public void ReleaseStopped(Guid leaseId) => store.Write(s =>
    {
        var lease = s.Workspaces.ListAllActiveLeases().FirstOrDefault(l => l.Id == leaseId)
            ?? throw HarnessException.NotFound("Активное владение каталогом");
        RequireStopped(s, lease);
        Release(s, lease);
        return 0;
    });

    private static void RequireStopped(IDataSession s, WorkspaceLease lease)
    {
        if (s.Runs.ListByTicket(lease.TicketId).Any(r => !r.IsTerminal || r.PotentiallyActive))
            throw HarnessException.Busy("Сначала остановите все запуски по тикету и подтвердите остановку процессов.");
    }

    /// <summary>Ticket reassignment calls this only after all affected runs are confirmed stopped.</summary>
    public string? ReleaseForTickets(IDataSession s, IReadOnlyCollection<Guid> ticketIds)
    {
        var leases = s.Workspaces.ListAllActiveLeases().Where(l => ticketIds.Contains(l.TicketId) && l.State != "Releasing").ToList();
        if (leases.Any(l => s.Runs.ListByTicket(l.TicketId).Any(r => !r.IsTerminal || r.PotentiallyActive)))
            return "Процесс прежнего владельца каталога ещё может работать.";
        foreach (var lease in leases)
            Release(s, lease);
        return null;
    }

    /// <summary>Terminal tickets release shared writers or mark worktrees for inspection.</summary>
    public int ReleaseFinished()
    {
        var ready = store.Read(s => s.Workspaces.ListAllActiveLeases().Any(l => l.State != "Releasing" &&
            s.Tickets.Get(l.TicketId)?.IsTerminal == true
            && s.Runs.ListByTicket(l.TicketId).All(r => r.IsTerminal && !r.PotentiallyActive)));
        if (!ready)
            return 0;
        return store.Write(s =>
        {
            var count = 0;
            foreach (var lease in s.Workspaces.ListAllActiveLeases().Where(l => l.State != "Releasing"))
            {
                var ticket = s.Tickets.Get(lease.TicketId);
                if (ticket is null || !ticket.IsTerminal
                    || s.Runs.ListByTicket(lease.TicketId).Any(r => !r.IsTerminal || r.PotentiallyActive))
                    continue;
                Release(s, lease);
                count++;
            }
            return count;
        });
    }

    private void Release(IDataSession s, WorkspaceLease lease)
    {
        lease.State = lease.IsWorktree ? "Releasing" : "Released";
        s.Workspaces.UpdateLease(lease);
        var workspace = s.Workspaces.Get(lease.WorkspaceId)!;
        log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
            lease.IsWorktree ? $"Worktree проекта {workspace.Name} ожидает проверки и освобождения" : $"Освобождена запись в проект {workspace.Name}",
            details: new { leaseId = lease.Id, workspaceId = workspace.Id });
    }

    [SupportedOSPlatform("windows")]
    private static bool Overlaps(string a, string b) => PathGuard.IsInside(a, b) || PathGuard.IsInside(b, a);
}
