using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;
using Harness.Core.Commands;
using Harness.Core.Data;
using Harness.Core.Model;
using Harness.Core.Runtime;

namespace Harness.Core.Tools.Git;

/// <summary>
/// Git tools v1 (spec 13 section 14, plan 21): status, diff, log, stage and commit through <see cref="SafeGit"/>.
/// The repository and its real git-dir/common-dir must be inside granted folders; staged paths go through
/// the PermissionEvaluator; secrets are never staged; a commit contains only what this assignment staged,
/// is built with plumbing (write-tree, commit-tree) and moves HEAD with a compare-and-swap (update-ref old).
/// Index and HEAD changes of one repository are serialized. Reset, clean, push, rebase and force do not exist.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class GitToolExecutor(PermissionEvaluator permissions, IHarnessStore store, SafeGit git, Func<(string Name, string Email)?> identity)
    : IToolExecutor
{
    private const int MaxStatusEntries = 500;
    private const int MaxDiffChars = 200_000;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> RepoGates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] SecretPatterns =
        [".env", ".env.*", "*.pem", "*.key", "*.pfx", "*.p12", "id_rsa*", "id_ed25519*", "*.kdbx", "credentials*", "secrets.json", "*.secret"];

    public IReadOnlySet<string> Operations { get; } = new HashSet<string>(StringComparer.Ordinal)
        { "git_status", "git_diff", "git_log", "git_stage", "git_commit" };

    /// <summary>Test hook between the effect record and the commit (crash injection).</summary>
    internal Action? BeforeRefUpdate { get; set; }

    public PreparedToolOperation Prepare(RunContext context, AgentCommand command)
    {
        var p = new Payload(command.Payload);
        if (command.ExpectedVersion is not null)
            throw HarnessException.Invalid("Версия тикета не относится к Git.");
        var write = command.Operation is "git_stage" or "git_commit";
        var repo = Repository(context.Run.Id, command.Operation, p.Str("repo", 1000), write ? Need.Write : Need.Read, null);
        var policy = repo.Decision.Policy;
        switch (command.Operation)
        {
            case "git_status" or "git_log":
                p.OptInt("maxCount", 20, 1, 100);
                p.NoOtherFields();
                return Prepared(command, repo, Normalized(p, ("repo", repo.Top)), command.Operation + ": " + repo.Top, Access.Allow);
            case "git_diff":
                var diffPaths = Paths(context.Run.Id, command.Operation, repo, p.OptStrings("paths", 200), Need.Read);
                p.OptBool("staged", false);
                p.NoOtherFields();
                return Prepared(command, repo, Normalized(p, ("repo", repo.Top), ("paths", diffPaths.Count == 0 ? null : diffPaths)),
                    "git_diff: " + repo.Top, Access.Allow);
            case "git_stage":
            {
                var raw = p.OptStrings("paths", 200);
                p.NoOtherFields();
                if (raw.Count == 0)
                    throw HarnessException.Invalid("Укажите пути для git_stage.");
                var (paths, access) = StagePaths(context.Run.Id, command.Operation, repo, raw);
                if (git.ExecutableConfig(repo.Top) is { } danger)
                    throw HarnessException.Denied(danger);
                var preview = "Добавить в индекс:\n" + string.Join("\n", paths.Select(x => "  " + x)) + "\n\n"
                    + Bounded(git.Run(repo.Top, 30_000, ["diff", "--no-color", "--no-ext-diff", "--no-textconv", "--stat", "--", .. paths]).Stdout, 20_000);
                return Prepared(command, repo, Normalized(p, ("repo", repo.Top), ("paths", paths)), "git_stage: " + repo.Top,
                    PermissionEvaluator.Combine(access, policy.Git.Stage), preview);
            }
            case "git_commit":
            {
                var message = p.Str("message", 5000);
                var expectedHead = p.OptStr("expectedHead", 64);
                p.NoOtherFields();
                if (git.ExecutableConfig(repo.Top) is { } danger)
                    throw HarnessException.Denied(danger);
                var head = git.Head(repo.Top) ?? throw HarnessException.Invalid("Не удалось прочитать HEAD.");
                if (expectedHead is not null && !string.Equals(expectedHead, head, StringComparison.OrdinalIgnoreCase))
                    throw HarnessException.Conflict("HEAD изменился: перечитайте git_status/git_log.");
                var staged = Staged(repo.Top);
                if (staged.Count == 0)
                    throw HarnessException.Invalid("Индекс пуст: нечего коммитить.");
                var foreign = ForeignStaged(context, repo.Top, staged);
                if (foreign.Count > 0)
                    throw HarnessException.Conflict("В индексе есть изменения, которые этот сотрудник не добавлял: " +
                        string.Join(", ", foreign.Take(5)) + ". Они не включаются автоматически.");
                var tree = git.Ok(repo.Top, 30_000, "write-tree").Trim();
                var preview = $"Сообщение: {message}\nHEAD: {(head.Length == 0 ? "(пустая ветка)" : head)}\nФайлы:\n"
                    + string.Join("\n", staged.Select(x => "  " + x)) + "\n\n"
                    + Bounded(git.Run(repo.Top, 30_000, "diff", "--cached", "--no-color", "--no-ext-diff", "--no-textconv", "--stat").Stdout, 20_000);
                return Prepared(command, repo, Normalized(p, ("repo", repo.Top), ("expectedHead", head), ("indexTree", tree)),
                    "git_commit: " + repo.Top, policy.Git.Commit, preview);
            }
            default:
                throw HarnessException.Denied("Инструмент не реализован.");
        }
    }

    public async Task<ToolExecutionResult> ExecuteAsync(ToolExecutionContext context, AgentCommand command, CancellationToken ct)
    {
        var p = new Payload(command.Payload);
        var write = command.Operation is "git_stage" or "git_commit";
        Repo repo;
        try
        {
            repo = Repository(context.Run.Run.Id, command.Operation, p.Str("repo", 1000), write ? Need.Write : Need.Read, context.PolicyVersion);
        }
        catch (HarnessException ex)
        {
            throw new ToolNotExecutedException(ex.Message, ex);
        }
        if (!write)
        {
            try
            {
                return Read(command.Operation, repo, p);
            }
            catch (Exception ex) when (ex is HarnessException or IOException)
            {
                throw new ToolNotExecutedException(ex.Message, ex);
            }
        }
        var gate = RepoGates.GetOrAdd(repo.CommonDir, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(TimeSpan.FromSeconds(60), ct))
            throw new ToolNotExecutedException("Индекс репозитория долго изменяется другим вызовом.", code: "Busy");
        try
        {
            return command.Operation == "git_stage" ? Stage(context, repo, p) : Commit(context, repo, p);
        }
        finally
        {
            gate.Release();
        }
    }

    private ToolExecutionResult Read(string operation, Repo repo, Payload p)
    {
        switch (operation)
        {
            case "git_status":
            {
                p.NoOtherFields();
                var head = git.Head(repo.Top);
                var branch = git.Run(repo.Top, 10_000, "symbolic-ref", "--quiet", "--short", "HEAD").Stdout.Trim();
                var entries = git.Ok(repo.Top, 60_000, "status", "--porcelain=v1", "-z", "--untracked-files=normal", "--no-renames")
                    .Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();
                var shown = entries.Take(MaxStatusEntries).Select(e => new { index = e[0].ToString(), worktree = e[1].ToString(), path = e[3..] }).ToList();
                return new(new { repo = repo.Top, branch = branch.Length == 0 ? null : branch, head, entries = shown, truncated = entries.Count > MaxStatusEntries },
                    $"Изменений: {entries.Count}", entries.Count > MaxStatusEntries) { BeforeVersion = head };
            }
            case "git_diff":
            {
                var paths = p.OptStrings("paths", 200);
                var staged = p.OptBool("staged", false);
                p.NoOtherFields();
                string[] args = ["diff", "--no-color", "--no-ext-diff", "--no-textconv", .. (staged ? new[] { "--cached" } : []), "--", .. paths];
                var output = git.Run(repo.Top, 60_000, args);
                if (output.Code != 0)
                    throw HarnessException.Invalid("git diff: " + output.Stderr.Trim());
                var truncated = output.Truncated || output.Stdout.Length > MaxDiffChars;
                return new(new { repo = repo.Top, staged, diff = Bounded(output.Stdout, MaxDiffChars), truncated }, $"diff {output.Stdout.Length} символов", truncated);
            }
            default:
            {
                var max = p.OptInt("maxCount", 20, 1, 100);
                p.NoOtherFields();
                if (git.Head(repo.Top) is "" or null)
                    return new(new { repo = repo.Top, commits = Array.Empty<object>() }, "Коммитов нет");
                var log = git.Ok(repo.Top, 30_000, "log", "--no-color", "-n", max.ToString(), "--date=iso-strict", "--format=%H%x1f%an%x1f%ad%x1f%s%x1e");
                var commits = log.Split('\x1e', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(line => line.Split('\x1f')).Where(f => f.Length == 4)
                    .Select(f => new { hash = f[0], author = f[1], date = f[2], subject = f[3] }).ToList();
                return new(new { repo = repo.Top, commits }, $"Коммитов: {commits.Count}");
            }
        }
    }

    private ToolExecutionResult Stage(ToolExecutionContext context, Repo repo, Payload p)
    {
        IReadOnlyList<string> paths;
        try
        {
            var raw = p.OptStrings("paths", 200);
            p.NoOtherFields();
            (paths, _) = StagePaths(context.Run.Run.Id, "git_stage", repo, raw, context.PolicyVersion);
            if (git.ExecutableConfig(repo.Top) is { } danger)
                throw HarnessException.Denied(danger);
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "git-stage", repo = repo.Top, paths }));
        }
        catch (HarnessException ex)
        {
            throw new ToolNotExecutedException(ex.Message, ex);
        }
        var output = git.Run(repo.Top, 120_000, ["add", "--", .. paths]);
        if (output.Code != 0)
            throw new IOException("git add: " + output.Stderr.Trim()); // a failed add may have touched part of the index: reconcile
        return new(new { repo = repo.Top, staged = paths }, $"В индекс добавлено путей: {paths.Count}");
    }

    private ToolExecutionResult Commit(ToolExecutionContext context, Repo repo, Payload p)
    {
        string message, expectedHead, indexTree, commit;
        var refName = "HEAD";
        try
        {
            message = p.Str("message", 5000);
            expectedHead = p.OptStr("expectedHead", 64) ?? "";
            indexTree = p.Str("indexTree", 64);
            p.NoOtherFields();
            if (git.ExecutableConfig(repo.Top) is { } danger)
                throw HarnessException.Denied(danger);
            var head = git.Head(repo.Top) ?? throw HarnessException.Invalid("HEAD не читается.");
            if (!string.Equals(head, expectedHead, StringComparison.OrdinalIgnoreCase))
                throw HarnessException.Conflict("HEAD изменился после запроса: коммит отменён.");
            var tree = git.Ok(repo.Top, 30_000, "write-tree").Trim();
            if (!string.Equals(tree, indexTree, StringComparison.OrdinalIgnoreCase))
                throw HarnessException.Conflict("Индекс изменился после запроса: коммит отменён.");
            var foreign = ForeignStaged(context.Run, repo.Top, Staged(repo.Top));
            if (foreign.Count > 0)
                throw HarnessException.Conflict("В индексе появились чужие изменения: " + string.Join(", ", foreign.Take(5)) + ".");
            var who = identity() ?? throw HarnessException.Invalid("В глобальной конфигурации Git нет user.name/user.email для автора коммита.");
            string[] parents = expectedHead.Length == 0 ? [] : ["-p", expectedHead];
            var created = git.Run(repo.Top, 30_000, ["-c", "user.name=" + who.Name, "-c", "user.email=" + who.Email,
                "commit-tree", tree, .. parents, "-m", message + "\n\nHarness-Agent: " + context.Run.Agent.Name]);
            if (created.Code != 0)
                throw HarnessException.Invalid("git commit-tree: " + created.Stderr.Trim());
            commit = created.Stdout.Trim();
            context.RecordEffect(JsonSerializer.Serialize(new { kind = "git-commit", repo = repo.Top, @ref = refName, before = expectedHead, after = commit }));
        }
        catch (HarnessException ex)
        {
            throw new ToolNotExecutedException(ex.Message, ex);
        }
        BeforeRefUpdate?.Invoke();
        // Compare-and-swap: HEAD moves only if it still points at the commit the user approved.
        var update = git.Run(repo.Top, 30_000, "update-ref", "-m", "harness commit", refName, commit,
            expectedHead.Length == 0 ? new string('0', 40) : expectedHead);
        if (update.Code != 0)
            throw new ToolNotExecutedException("HEAD изменился в момент коммита: ветка не сдвинута (Conflict).", code: "Conflict");
        return new(new { repo = repo.Top, commit, parent = expectedHead }, $"Коммит {commit[..Math.Min(12, commit.Length)]}")
            { BeforeVersion = expectedHead, AfterVersion = commit };
    }

    private sealed record Repo(string Top, string CommonDir, PathDecision Decision);

    /// <summary>The repository root plus its real git-dir and common-dir, each inside a folder granted for the need.</summary>
    private Repo Repository(Guid runId, string operation, string path, Need need, long? policyVersion)
    {
        var decision = permissions.ResolvePath(runId, operation, path, Need.Read, policyVersion);
        var full = decision.Path.FullPath;
        if (!Directory.Exists(full))
            throw HarnessException.Invalid("repo должен быть каталогом репозитория.");
        var info = git.Run(full, 10_000, "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir", "--git-common-dir");
        if (info.Code != 0)
            throw HarnessException.Invalid("Это не Git-репозиторий: " + info.Stderr.Trim());
        var lines = info.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 3)
            throw HarnessException.Invalid("Git вернул неожиданный ответ rev-parse.");
        var (top, gitDir, common) = (PathGuard.Normalize(lines[0]), PathGuard.Normalize(lines[1]), PathGuard.Normalize(lines[2]));
        if (!string.Equals(top, full, StringComparison.OrdinalIgnoreCase))
            throw HarnessException.Invalid($"Укажите корень репозитория: {top}.");
        if (need == Need.Write)
            permissions.ResolvePath(runId, operation, top, Need.Write, policyVersion);
        foreach (var dir in new[] { gitDir, common })
        {
            permissions.RequireNotProtected(dir);
            if (PathGuard.RuleFor(dir, decision.Policy.Folders) is not { } rule || rule.For(need) == Access.Deny)
                throw HarnessException.Denied("Каталог Git этого репозитория вне разрешённых папок.");
        }
        return new Repo(top, common, decision);
    }

    private IReadOnlyList<string> Paths(Guid runId, string operation, Repo repo, IReadOnlyList<string> raw, Need need, long? policyVersion = null) =>
        raw.Select(path =>
        {
            var full = Path.IsPathFullyQualified(path) ? path : Path.Combine(repo.Top, path);
            var resolved = permissions.ResolvePath(runId, operation, full, need, policyVersion).Path.FullPath;
            if (!PathGuard.IsInside(repo.Top, resolved) || string.Equals(resolved, repo.Top, StringComparison.OrdinalIgnoreCase))
                throw HarnessException.Invalid("Путь вне репозитория или сам корень: укажите файлы.");
            return Path.GetRelativePath(repo.Top, resolved).Replace('\\', '/');
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private (IReadOnlyList<string> Paths, Access Access) StagePaths(Guid runId, string operation, Repo repo, IReadOnlyList<string> raw,
        long? policyVersion = null)
    {
        var access = new List<Access>();
        var paths = raw.Select(path =>
        {
            var full = Path.IsPathFullyQualified(path) ? path : Path.Combine(repo.Top, path);
            var decision = permissions.ResolvePath(runId, operation, full, Need.Write, policyVersion);
            access.Add(decision.Access);
            var name = Path.GetFileName(decision.Path.FullPath);
            if (SecretPatterns.Any(pattern => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)))
                throw HarnessException.Denied($"Файл {name} похож на секрет: git_stage его не добавляет.");
            if (!PathGuard.IsInside(repo.Top, decision.Path.FullPath) || string.Equals(decision.Path.FullPath, repo.Top, StringComparison.OrdinalIgnoreCase))
                throw HarnessException.Invalid("Путь вне репозитория или сам корень: укажите файлы.");
            if (Directory.Exists(decision.Path.FullPath))
                throw HarnessException.Invalid("git_stage добавляет файлы, а не каталоги целиком.");
            return Path.GetRelativePath(repo.Top, decision.Path.FullPath).Replace('\\', '/');
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return (paths, PermissionEvaluator.Combine([.. access]));
    }

    private List<string> Staged(string top) =>
        git.Ok(top, 30_000, "diff", "--cached", "--name-only", "-z", "--no-renames").Split('\0', StringSplitOptions.RemoveEmptyEntries).ToList();

    /// <summary>Staged paths that this assignment did not stage through git_stage: user's or another employee's work.</summary>
    private List<string> ForeignStaged(RunContext context, string top, IReadOnlyList<string> staged)
    {
        var own = store.Read(s => s.Tools.ListInvocationsByTicket(context.Run.TicketId, context.Run.AssignmentEpoch, 500))
            .Where(i => i.Tool == "git_stage" && i.State == ToolInvocationState.Completed && i.ArgumentsJson is not null && i.AgentId == context.Agent.Id)
            .SelectMany(i => JsonDocument.Parse(i.ArgumentsJson!).RootElement.GetProperty("payload") is var payload
                && payload.TryGetProperty("repo", out var r) && string.Equals(r.GetString(), top, StringComparison.OrdinalIgnoreCase)
                && payload.TryGetProperty("paths", out var paths) ? paths.EnumerateArray().Select(x => x.GetString()!) : [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return staged.Where(path => !own.Contains(path)).ToList();
    }

    private static PreparedToolOperation Prepared(AgentCommand command, Repo repo, JsonElement payload, string description, Access access,
        string preview = "") =>
        new(command with { Payload = payload }, repo.Decision.PolicyVersion, access == Access.Ask,
            JsonSerializer.Serialize(payload, CommandJson.Options), description, preview) { Target = repo.Top };

    private static JsonElement Normalized(Payload p, params (string Field, object? Value)[] overrides)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in p.Root.EnumerateObject())
            map[property.Name] = property.Value.Clone();
        foreach (var (field, value) in overrides)
        {
            if (value is null)
                map.Remove(field);
            else
                map[field] = value;
        }
        return JsonSerializer.SerializeToElement(map, CommandJson.Options);
    }

    private static string Bounded(string text, int max) => text.Length <= max ? text : text[..max] + "\n...[обрезано]";
}
