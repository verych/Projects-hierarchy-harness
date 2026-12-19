using System.Runtime.Versioning;
using System.Text;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;
using Harness.Core.Tools;

namespace Harness.Core.Workspaces;

/// <summary>
/// Explicit user integration of a finished worktree (stage 12.5) and its final safe release (stage 12.6).
/// Integration copies changed files onto the source repository only when both sides still stand on the
/// recorded base commit; any divergence is a conflict for the user, never a hidden merge or reset.
/// Release stores a handoff snapshot of the changes as an artifact before any cleanup and removes the
/// directory only when it is clean or the user explicitly acknowledged discarding the changes.
/// </summary>
public sealed class WorkspaceIntegration(IHarnessStore store, RuntimeLog log)
{
    /// <summary>Returns the list of applied changes ("создан/изменён/удалён path"). Nothing is staged or committed.</summary>
    [SupportedOSPlatform("windows")]
    public IReadOnlyList<string> Integrate(Guid leaseId)
    {
        var (lease, workspace) = store.Read(s =>
        {
            var lease = s.Workspaces.ListAllActiveLeases().FirstOrDefault(l => l.Id == leaseId)
                ?? throw HarnessException.NotFound("Владение каталогом");
            RequireStopped(s, lease);
            return (lease, s.Workspaces.Get(lease.WorkspaceId)!);
        });
        if (!lease.IsWorktree)
            throw HarnessException.Invalid("Результат общего каталога уже находится в исходном репозитории.");
        var baseCommit = lease.BaseCommit ?? workspace.BaseCommit
            ?? throw HarnessException.Invalid("У проекта нет исходного commit для интеграции.");
        if (!SameCommit(GitRepositoryProbe.HeadCommit(workspace.RepositoryPath), baseCommit))
            throw HarnessException.Conflict("Исходный репозиторий ушёл от исходного commit; интеграция требует ручного решения.");
        var (repoEntries, _) = GitRepositoryProbe.ChangedFiles(workspace.RepositoryPath);
        if (repoEntries.Count > 0)
            throw HarnessException.Conflict("В исходном репозитории есть незакоммиченные изменения; интеграция требует чистого состояния.");
        if (!SameCommit(GitRepositoryProbe.HeadCommit(lease.Path), baseCommit))
            throw HarnessException.Conflict("В worktree есть собственные commit; интегрируются только файлы, без истории Git.");
        var (entries, truncated) = GitRepositoryProbe.ChangedFiles(lease.Path, GitRepositoryProbe.MaxIntegrationEntries);
        if (truncated)
            throw HarnessException.Conflict($"В worktree больше {GitRepositoryProbe.MaxIntegrationEntries} изменённых файлов: интеграция частями не выполняется, перенесите результат вручную.");
        // The whole plan is validated before the source repository is touched.
        var plan = entries.Select(entry =>
        {
            var status = entry[..2];
            var relative = entry[3..];
            var target = SafeJoin(workspace.RepositoryPath, relative)
                ?? throw HarnessException.Invalid($"Git сообщил небезопасный путь {relative}.");
            var source = Path.Combine(lease.Path, relative);
            var delete = status.Contains('D');
            if (!delete && !File.Exists(source))
                throw HarnessException.Conflict($"{relative} из списка Git не является обычным файлом worktree (каталог или подмодуль): интегрируйте вручную.");
            return new IntegrationStep(relative, source, target, delete, status.Contains('?'));
        }).ToList();
        var applied = Apply(plan, lease, workspace);
        store.Write(s =>
        {
            log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
                $"Результат worktree интегрирован в {workspace.Name}: файлов {applied.Count}", byUser: true,
                details: new { leaseId = lease.Id, applied });
            return 0;
        });
        return applied;
    }

    private sealed record IntegrationStep(string Relative, string Source, string Target, bool Delete, bool Created);

    /// <summary>Test hook to fail integration after the given number of applied steps.</summary>
    internal Action<int>? BeforeIntegrationStep { get; set; }

    /// <summary>
    /// Applies the plan keeping a copy of every file it replaces or deletes. A failure in the middle rolls the
    /// source repository back and records what happened; files that could not be restored are named in the
    /// error and their copies are kept for the user.
    /// </summary>
    private List<string> Apply(List<IntegrationStep> plan, WorkspaceLease lease, Workspace workspace)
    {
        var backupDir = Path.Combine(Path.GetTempPath(), $"harness-integrate-{lease.Id:N}-{Guid.NewGuid():N}");
        var done = new List<(IntegrationStep Step, string? Backup)>();
        var applied = new List<string>();
        IntegrationStep? current = null;
        var keepBackup = false;
        try
        {
            foreach (var step in plan)
            {
                current = step;
                BeforeIntegrationStep?.Invoke(done.Count);
                string? backup = null;
                if (File.Exists(step.Target))
                {
                    Directory.CreateDirectory(backupDir);
                    backup = Path.Combine(backupDir, done.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    File.Copy(step.Target, backup);
                }
                else if (step.Delete)
                    continue;
                done.Add((step, backup)); // before the change, so a partial copy is rolled back too
                if (step.Delete)
                {
                    File.Delete(step.Target);
                    applied.Add($"удалён {step.Relative}");
                    continue;
                }
                var directory = Path.GetDirectoryName(step.Target);
                if (directory is not null) Directory.CreateDirectory(directory);
                File.Copy(step.Source, step.Target, overwrite: true);
                applied.Add($"{(step.Created ? "создан" : "изменён")} {step.Relative}");
            }
            return applied;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var notRestored = Rollback(done);
            keepBackup = notRestored.Count > 0;
            store.Write(s =>
            {
                log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
                    notRestored.Count == 0
                        ? $"Интеграция worktree прервана на {current?.Relative}, исходный репозиторий возвращён в прежнее состояние"
                        : $"Интеграция worktree прервана на {current?.Relative}, не возвращено файлов: {notRestored.Count}",
                    EventSeverity.Warning, byUser: true,
                    details: new { leaseId = lease.Id, failedAt = current?.Relative, error = ex.Message, appliedBeforeFailure = applied, notRestored,
                        backupDir = keepBackup ? backupDir : null });
                return 0;
            });
            throw HarnessException.Conflict(notRestored.Count == 0
                ? $"Интеграция прервана на {current?.Relative}: {ex.Message} Исходный репозиторий возвращён в прежнее состояние."
                : $"Интеграция прервана на {current?.Relative}: {ex.Message} Не удалось вернуть: {string.Join(", ", notRestored)}. Копии прежних файлов сохранены в {backupDir}.");
        }
        finally
        {
            if (!keepBackup)
                try { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, recursive: true); }
                catch (IOException) { } // a leftover temporary copy is harmless
                catch (UnauthorizedAccessException) { }
        }
    }

    private static List<string> Rollback(List<(IntegrationStep Step, string? Backup)> done)
    {
        var notRestored = new List<string>();
        for (var i = done.Count - 1; i >= 0; i--)
        {
            var (step, backup) = done[i];
            try
            {
                if (backup is not null) File.Copy(backup, step.Target, overwrite: true);
                else if (File.Exists(step.Target)) File.Delete(step.Target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                notRestored.Add(step.Relative);
            }
        }
        return notRestored;
    }

    [SupportedOSPlatform("windows")]
    public void FinishRelease(Guid leaseId, bool discardChanges)
    {
        var (lease, workspace) = store.Read(s =>
        {
            var lease = s.Workspaces.ListAllActiveLeases().FirstOrDefault(l => l.Id == leaseId)
                ?? throw HarnessException.NotFound("Владение каталогом");
            if (!lease.IsWorktree)
                throw HarnessException.Invalid("Освобождение общего каталога не требует удаления worktree.");
            RequireStopped(s, lease);
            return (lease, s.Workspaces.Get(lease.WorkspaceId)!);
        });
        var snapshot = BuildSnapshot(lease.Path, lease.BaseCommit ?? workspace.BaseCommit ?? "HEAD", out var dirty);
        if (dirty && !discardChanges)
            throw HarnessException.Busy("В worktree есть изменения: интегрируйте их или явно подтвердите удаление без сохранения.");
        try
        {
            if (Directory.Exists(lease.Path))
                GitRepositoryProbe.RemoveWorktree(workspace.RepositoryPath, lease.Path, force: dirty);
            // Also after a manual deletion: stale metadata would keep the branch checked out.
            GitRepositoryProbe.PruneWorktrees(workspace.RepositoryPath);
        }
        catch (HarnessException)
        {
            store.Write(s =>
            {
                log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
                    "Удаление worktree не удалось: каталог остался для ручной проверки", EventSeverity.Warning,
                    details: new { leaseId = lease.Id });
                return 0;
            });
            throw;
        }
        store.Write(s =>
        {
            var current = s.Workspaces.ListAllActiveLeases().First(l => l.Id == lease.Id);
            current.State = "Released";
            s.Workspaces.UpdateLease(current);
            if (snapshot is not null)
                s.Tools.InsertArtifact(new Artifact
                {
                    Id = Guid.NewGuid(), TeamId = workspace.TeamId, OwnerAgentId = lease.AgentId, TicketId = lease.TicketId,
                    Name = $"worktree-handoff-{lease.Id.ToString("N")[..8]}.txt", Kind = "text",
                    Content = snapshot, SourcePath = lease.Path, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(snapshot))), CreatedAt = s.Now,
                });
            log.Emit(s, new EventScope(workspace.TeamId, lease.AgentId, lease.TicketId), EventTypes.WorkspaceChanged,
                $"Worktree освобождён и удалён: {lease.Path}", byUser: true,
                details: new { leaseId = lease.Id, discardChanges, snapshotSaved = snapshot is not null });
            return 0;
        });
    }

    private const int MaxSnapshotFileChars = 20_000;

    [SupportedOSPlatform("windows")]
    private string? BuildSnapshot(string path, string baseCommit, out bool dirty)
    {
        var (entries, filesTruncated) = GitRepositoryProbe.ChangedFiles(path);
        dirty = entries.Count > 0;
        var (diff, diffTruncated) = (string.Empty, false);
        string? diffError = null;
        try
        {
            var (raw, truncated) = GitRepositoryProbe.Diff(path, baseCommit);
            diff = RuntimeLog.Truncate(log.Masker.Apply(raw), GitRepositoryProbe.MaxDiffChars);
            diffTruncated = truncated;
        }
        catch (HarnessException ex) { diffError = ex.Message; }
        // Untracked files are absent from the diff; their text content is the only surviving copy.
        var untracked = new StringBuilder();
        foreach (var entry in entries.Where(e => e.StartsWith("??", StringComparison.Ordinal)))
        {
            var full = Path.Combine(path, entry[3..]);
            var text = ReadBoundedText(full);
            if (text is null) continue;
            untracked.Append($"\n--- {entry[3..]} ---\n{RuntimeLog.Truncate(log.Masker.Apply(text), MaxSnapshotFileChars)}");
        }
        return entries.Count > 0 || diff.Length > 0 || untracked.Length > 0
            ? $"Файлы:\n{string.Join("\n", entries)}{(filesTruncated ? "\n(список обрезан)" : "")}\n\nDiff:\n{diff}{(diffTruncated ? "\n(diff обрезан)" : "")}"
                + (diffError is null ? "" : $"\n(diff недоступен: {diffError})")
                + (untracked.Length > 0 ? $"\n\nСодержимое новых файлов (обрезано по {MaxSnapshotFileChars} знаков на файл):{untracked}" : "")
            : null;
    }

    private static string? ReadBoundedText(string full)
    {
        if (!File.Exists(full)) return null;
        try
        {
            using var reader = new StreamReader(full);
            var buffer = new char[MaxSnapshotFileChars + 1];
            var n = reader.Read(buffer, 0, buffer.Length);
            var text = new string(buffer, 0, n);
            return text.Contains('\0') ? "(двоичный файл)" : text;
        }
        catch (IOException) { return "(файл недоступен для чтения)"; }
        catch (UnauthorizedAccessException) { return "(файл недоступен для чтения)"; }
    }

    private static void RequireStopped(IDataSession s, WorkspaceLease lease)
    {
        if (s.Runs.ListByTicket(lease.TicketId).Any(r => !r.IsTerminal || r.PotentiallyActive))
            throw HarnessException.Busy("Сначала остановите все запуски по тикету и подтвердите остановку процессов.");
    }

    private static bool SameCommit(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    [SupportedOSPlatform("windows")]
    private static string? SafeJoin(string root, string relative)
    {
        if (relative.Split('/', '\\').Any(p => p is "." or ".." or ""))
            return null;
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return PathGuard.IsInside(root, full) ? full : null;
    }
}
